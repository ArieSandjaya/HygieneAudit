using HygieneAudit.Domain.DTOs;
using HygieneAudit.Domain;
using HygieneAudit.Domain.Entities;
using HygieneAudit.Domain.Interfaces;
using HygieneAudit.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace HygieneAudit.Infrastructure.Repositories;

public class AuditRepository : Repository<Audit>, IAuditRepository
{
    public AuditRepository(HygieneAuditDbContext context) : base(context) { }

    public async Task<Audit?> GetByIdWithItemsAsync(string id)
    {
        return await _context.Audits
            .Include(a => a.Tenant)
            .Include(a => a.Pic)
            .Include(a => a.Items)
                .ThenInclude(i => i.Photos)
            .FirstOrDefaultAsync(a => a.Id == id);
    }

    // Used by the display endpoint: loads items but only fetches photo IDs, never the blobs.
    public async Task<Audit?> GetByIdForDisplayAsync(string id)
    {
        // Read-only display query: AsNoTracking so the stub photo objects we
        // attach below (id-only, no blob) never enter the change tracker. This
        // also keeps the request's other DbContext operations clean — e.g. an
        // access check followed by a write must not be polluted with phantom
        // photo rows.
        //
        // NOTE: EF Core 3.1 does not support filtered/ordered Include
        // (e.g. .Include(a => a.Items.OrderBy(...))) — that is an EF Core 5.0+
        // feature and throws InvalidOperationException at runtime here. Load the
        // items unordered and sort in memory after materialization instead.
        var audit = await _context.Audits
            .AsNoTracking()
            .Include(a => a.Tenant)
            .Include(a => a.Pic)
            .Include(a => a.Items)
            .FirstOrDefaultAsync(a => a.Id == id);

        if (audit == null) return null;

        // Fetch just id + itemId — the blob column (PhotoUrl) is not selected.
        var photoIds = await _context.Set<AuditItemPhoto>()
            .Where(p => p.AuditItem.AuditId == id)
            .Select(p => new { p.AuditItemId, p.Id })
            .ToListAsync();

        var byItem = photoIds.ToLookup(p => p.AuditItemId);
        foreach (var item in audit.Items)
        {
            item.Photos = byItem[item.Id]
                .Select(p => new AuditItemPhoto { Id = p.Id })
                .ToList();
        }

        // Apply display ordering client-side (Category, then Id).
        audit.Items = audit.Items.OrderBy(i => i.Category).ThenBy(i => i.Id).ToList();

        return audit;
    }

    public async Task<IEnumerable<Audit>> GetByTenantIdAsync(int tenantId)
    {
        return await _context.Audits
            .Include(a => a.Items)
                .ThenInclude(i => i.Photos)
            .Where(a => a.TenantId == tenantId)
            .OrderByDescending(a => a.Date)
            .ToListAsync();
    }

    public async Task<IEnumerable<Audit>> GetLatestPerTenantAsync()
    {
        // EF Core 3.1 cannot translate a server-side GroupBy that projects a
        // non-aggregate (g.OrderByDescending(...).First()). Materialize first,
        // then group/pick the latest per tenant in memory (same pattern as
        // GetFilteredAsync below).
        var audits = await _context.Audits
            .Include(a => a.Tenant)
            .Include(a => a.Pic)
            .Include(a => a.Items)  // no photos — list view only needs counts
            .ToListAsync();

        return audits
            .GroupBy(a => a.TenantId)
            .Select(g => g.OrderByDescending(a => a.Date).First())
            .OrderByDescending(a => a.Date)
            .ToList();
    }

    public async Task<IEnumerable<Audit>> GetFilteredAsync(string? status, string? type, string? search, DateTime? from = null, DateTime? to = null)
    {
        var query = _context.Audits
            .Include(a => a.Tenant)
            .Include(a => a.Pic)
            .Include(a => a.Items)
                .ThenInclude(i => i.Photos)  // filenames needed for Excel photo embedding
            .AsQueryable();

        if (!string.IsNullOrEmpty(status) && status != "all" &&
            Enum.TryParse<AuditStatus>(status, ignoreCase: true, out var auditStatus))
            query = query.Where(a => a.Status == auditStatus);

        if (!string.IsNullOrEmpty(type) && type != "all")
        {
            // Filter on Audit.IsGas (the value recorded at audit creation time),
            // not Tenant.UsesGas (the current master record). This preserves correct
            // historical filtering even when a tenant's gas setup changes later.
            bool isGas = type == "gas";
            query = query.Where(a => a.IsGas == isGas);
        }

        if (!string.IsNullOrEmpty(search))
            query = query.Where(a => a.Tenant.Name.Contains(search));

        // Rentang tanggal audit (inklusif). Diterapkan sebelum dikelompokkan, sehingga
        // yang tampil adalah audit terbaru tiap tenant DI DALAM rentang tersebut.
        if (from.HasValue)
            query = query.Where(a => a.Date >= from.Value.Date);

        if (to.HasValue)
        {
            var end = to.Value.Date.AddDays(1);
            query = query.Where(a => a.Date < end);
        }

        var audits = await query.ToListAsync();
        return audits
            .GroupBy(a => a.TenantId)
            .Select(g => g.OrderByDescending(a => a.Date).First())
            .OrderByDescending(a => a.Date);
    }

    public async Task<TenantHistory> GetTenantHistoryAsync(int tenantId)
    {
        var audits = await _context.Audits
            .Include(a => a.Items)
            .Include(a => a.Pic)
            .Where(a => a.TenantId == tenantId)
            .OrderByDescending(a => a.Date)
            .ToListAsync();

        var tenant = await _context.Tenants.FindAsync(tenantId);

        if (!audits.Any())
        {
            return new TenantHistory
            {
                TenantId = tenantId,
                TenantName = tenant?.Name ?? "Unknown",
                UsesGas = tenant?.UsesGas ?? false,
                TotalAudits = 0
            };
        }

        var recent = audits.Take(6).Select(a =>
        {
            var (total, pass, fail) = AuditScoring.Count(a.Items);
            return new RecentAuditDto
            {
                Id = a.Id,
                Date = a.Date,
                PicName = a.Pic?.Name ?? "Unknown",
                TotalItems = total,
                PassItems = pass,
                FailItems = fail, // explicit count — excludes null-status (unchecked) items
                PassRate = AuditScoring.Rate(pass, total)
            };
        }).ToList();

        var avgPass = audits.Average(a =>
        {
            var (total, pass, _) = AuditScoring.Count(a.Items);
            return total > 0 ? (double)pass / total * 100 : 0;
        });

        var lastAudit = audits.First();
        var daysSince = (DateTime.UtcNow - lastAudit.Date).Days;

        return new TenantHistory
        {
            TenantId = tenantId,
            TenantName = tenant?.Name ?? "Unknown",
            UsesGas = tenant?.UsesGas ?? false,
            TotalAudits = audits.Count,
            AveragePassRate = Math.Round(avgPass, 0),
            LastAuditDate = lastAudit.Date,
            DaysSinceLastAudit = daysSince == 0 ? "Hari ini" : 
                daysSince == 1 ? "Kemarin" : $"{daysSince} hari",
            RecentAudits = recent
        };
    }

    public async Task<IEnumerable<Audit>> GetRecentAsync(int picId, bool isAdmin, int limit = 100)
    {
        var query = _context.Audits
            .Include(a => a.Tenant)
            .Include(a => a.Pic)
            .Include(a => a.Items)  // no photos — list view only needs counts
            .AsQueryable();

        if (!isAdmin)
            query = query.Where(a => a.PicId == picId);

        return await query
            .OrderByDescending(a => a.CreatedAt)
            .Take(limit)
            .ToListAsync();
    }

    public async Task<string?> GetPhotoUrlAsync(int photoId)
    {
        var photo = await _context.Set<AuditItemPhoto>().FindAsync(photoId);
        return photo?.PhotoUrl;
    }

    // ---- Follow up ----

    public async Task<IEnumerable<Audit>> GetCompletedForFollowUpAsync()
    {
        return await _context.Audits
            .AsNoTracking()
            .Include(a => a.Tenant)
            .Include(a => a.Pic)
            .Include(a => a.Items)   // tanpa foto — list hanya butuh hitungan
            .Where(a => a.Status == AuditStatus.Completed)
            .OrderByDescending(a => a.Date)
            .ToListAsync();
    }

    public async Task<IReadOnlyList<FollowUpStat>> GetFollowUpStatsAsync()
    {
        // Materialize dulu, group di memori (EF Core 3.1 rapuh untuk GroupBy dengan navigasi).
        var rows = await _context.Set<AuditFollowUp>()
            .AsNoTracking()
            .Select(f => new { f.AuditItem.AuditId, f.CreatedAt })
            .ToListAsync();

        return rows
            .GroupBy(r => r.AuditId)
            .Select(g => new FollowUpStat
            {
                AuditId = g.Key,
                Count = g.Count(),
                LastAt = g.Max(x => x.CreatedAt)
            })
            .ToList();
    }

    public async Task<Audit?> GetByIdForFollowUpAsync(string id)
    {
        // Sama seperti GetByIdForDisplayAsync: AsNoTracking + foto audit hanya id (bukan blob),
        // dan tanpa filtered Include (tidak didukung EF Core 3.1) — urutkan di memori.
        var audit = await _context.Audits
            .AsNoTracking()
            .Include(a => a.Tenant)
            .Include(a => a.Pic)
            .Include(a => a.Items)
                .ThenInclude(i => i.FollowUps)
                    .ThenInclude(f => f.Pic)
            .Include(a => a.Items)
                .ThenInclude(i => i.FollowUps)
                    .ThenInclude(f => f.Photos)
            .FirstOrDefaultAsync(a => a.Id == id);

        if (audit == null) return null;

        var photoIds = await _context.Set<AuditItemPhoto>()
            .Where(p => p.AuditItem.AuditId == id)
            .Select(p => new { p.AuditItemId, p.Id })
            .ToListAsync();

        var byItem = photoIds.ToLookup(p => p.AuditItemId);
        foreach (var item in audit.Items)
        {
            item.Photos = byItem[item.Id].Select(p => new AuditItemPhoto { Id = p.Id }).ToList();
            item.FollowUps = item.FollowUps
                .OrderByDescending(f => f.CreatedAt)
                .ToList();
        }

        audit.Items = audit.Items.OrderBy(i => i.Category).ThenBy(i => i.Id).ToList();
        return audit;
    }

    public async Task<string?> GetFollowUpPhotoUrlAsync(int photoId)
    {
        var photo = await _context.Set<AuditFollowUpPhoto>().FindAsync(photoId);
        return photo?.PhotoUrl;
    }

    public async Task<IEnumerable<Audit>> GetCompletedForFollowUpReportAsync(string? type, string? search, DateTime? from, DateTime? to, bool includePhotos = false)
    {
        var query = _context.Audits
            .AsNoTracking()
            .Include(a => a.Tenant)
            .Include(a => a.Pic)
            .Include(a => a.Items)
                .ThenInclude(i => i.FollowUps)
                    .ThenInclude(f => f.Pic)
            .Where(a => a.Status == AuditStatus.Completed);

        // Foto hanya dimuat untuk export Excel (nama file / data URL lama bisa besar).
        if (includePhotos)
        {
            query = query
                .Include(a => a.Items).ThenInclude(i => i.Photos)
                .Include(a => a.Items).ThenInclude(i => i.FollowUps).ThenInclude(f => f.Photos);
        }

        if (!string.IsNullOrEmpty(type) && type != "all")
        {
            // Sama seperti GetFilteredAsync: pakai Audit.IsGas (nilai saat audit dibuat).
            bool isGas = type == "gas";
            query = query.Where(a => a.IsGas == isGas);
        }

        if (!string.IsNullOrWhiteSpace(search))
            query = query.Where(a => a.Tenant.Name.Contains(search));

        if (from.HasValue)
            query = query.Where(a => a.Date >= from.Value.Date);

        if (to.HasValue)
        {
            var end = to.Value.Date.AddDays(1);
            query = query.Where(a => a.Date < end);
        }

        return await query.OrderByDescending(a => a.Date).ToListAsync();
    }
}
