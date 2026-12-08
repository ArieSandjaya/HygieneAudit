using HygieneAudit.Application.DTOs;
using HygieneAudit.Application.Exceptions;
using HygieneAudit.Domain.DTOs;
using HygieneAudit.Domain;
using HygieneAudit.Domain.Entities;
using HygieneAudit.Domain.Interfaces;

namespace HygieneAudit.Application.Services;

public class AuditService : IAuditService
{
    private readonly IUnitOfWork _unitOfWork;

    public AuditService(IUnitOfWork unitOfWork)
    {
        _unitOfWork = unitOfWork;
    }

    public async Task<AuditResponse> CreateAuditAsync(CreateAuditRequest request)
    {
        var pic = (await _unitOfWork.Users.GetAllAsync()).FirstOrDefault(u => u.Id == request.PicId);
        if (pic == null || !pic.IsActive)
            throw new ValidationException("PIC yang dipilih tidak valid atau tidak aktif.");

        var templates = await _unitOfWork.Templates.GetAllAsync();
        var filteredTemplates = templates
            .Where(t => t.IsActive)
            .Where(t => !t.RequiresGas || (t.RequiresGas && request.IsGas))
            .OrderBy(t => t.Category)
            .ThenBy(t => t.DisplayOrder)
            .ThenBy(t => t.Name)
            .ToList();

        var audit = new Audit
        {
            Date = request.Date,
            TenantId = request.TenantId,
            PicId = request.PicId,
            IsGas = request.IsGas,
            Items = filteredTemplates.Select(t => new AuditItem
            {
                TemplateId = t.Id,
                Category = t.Category,
                Name = t.Name,
                IsMandatory = t.IsMandatory
            }).ToList()
        };

        await _unitOfWork.Audits.AddAsync(audit);
        await _unitOfWork.SaveChangesAsync();

        var saved = await _unitOfWork.Audits.GetByIdWithItemsAsync(audit.Id);
        return AuditResponse.FromEntity(saved!);
    }

    public async Task<AuditResponse?> GetAuditAsync(string id)
    {
        var audit = await _unitOfWork.Audits.GetByIdForDisplayAsync(id);
        return audit == null ? null : AuditResponse.FromEntity(audit);
    }

    public async Task<IEnumerable<AuditResponse>> GetAuditsAsync(int picId, bool isAdmin)
    {
        var audits = await _unitOfWork.Audits.GetRecentAsync(picId, isAdmin);
        return audits.Select(AuditResponse.FromEntity);
    }

    public async Task<IReadOnlyList<string>> SaveAuditItemAsync(string auditId, int templateId, AuditItemUpdate update)
    {
        var audit = await _unitOfWork.Audits.GetByIdWithItemsAsync(auditId);
        if (audit == null) throw new NotFoundException("Audit not found");
        if (audit.Status == AuditStatus.Completed)
            throw new ValidationException("Audit sudah selesai dan tidak dapat diedit.");

        var item = audit.Items.FirstOrDefault(i => i.TemplateId == templateId);
        if (item == null) throw new NotFoundException("Item not found");

        item.Status = update.Status?.ToLowerInvariant() switch
        {
            "pass" => AuditItemStatus.Pass,
            "fail" => AuditItemStatus.Fail,
            _      => (AuditItemStatus?)null
        };
        item.Note = update.Note;

        // Tanggal rencana follow up hanya berarti untuk temuan FAIL; selain itu dikosongkan.
        if (item.Status == AuditItemStatus.Fail && update.FollowUpDate.HasValue)
        {
            if (update.FollowUpDate.Value.Date < audit.Date.Date)
                throw new ValidationException("Tanggal follow up tidak boleh sebelum tanggal audit.");
            item.FollowUpDate = update.FollowUpDate.Value.Date;
        }
        else
        {
            item.FollowUpDate = null;
        }

        var removed = new List<string>();
        if (update.Photos != null)
        {
            // Incoming entries are a mix of references to already-saved photos
            // (".../api/audits/photos/{id}") and brand-new base64 data URLs.
            // Keep referenced photos, add new ones, drop the rest — never re-store
            // a reference URL as if it were image data.
            var keepIds = new HashSet<int>();
            var newPhotos = new List<string>();
            foreach (var entry in update.Photos)
            {
                if (string.IsNullOrWhiteSpace(entry)) continue;
                var idx = entry.LastIndexOf("/photos/", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0 && int.TryParse(entry.Substring(idx + "/photos/".Length), out var pid))
                    keepIds.Add(pid);
                else
                    newPhotos.Add(entry);
            }

            foreach (var p in item.Photos.ToList())
                if (!keepIds.Contains(p.Id))
                {
                    removed.Add(p.PhotoUrl);
                    item.Photos.Remove(p);
                }

            foreach (var url in newPhotos)
                item.Photos.Add(new AuditItemPhoto { PhotoUrl = url });
        }

        await _unitOfWork.SaveChangesAsync();
        return removed;
    }

    public async Task<string?> GetPhotoUrlAsync(int photoId)
        => await _unitOfWork.Audits.GetPhotoUrlAsync(photoId);

    public async Task<int> AddPhotoAsync(string auditId, int templateId, string filename)
    {
        var audit = await _unitOfWork.Audits.GetByIdWithItemsAsync(auditId);
        if (audit == null) throw new NotFoundException("Audit not found");
        if (audit.Status == AuditStatus.Completed)
            throw new ValidationException("Audit sudah selesai dan tidak dapat diedit.");

        var item = audit.Items.FirstOrDefault(i => i.TemplateId == templateId);
        if (item == null) throw new NotFoundException("Item not found");

        var photo = new AuditItemPhoto { PhotoUrl = filename };
        item.Photos.Add(photo);
        await _unitOfWork.SaveChangesAsync();
        return photo.Id;
    }

    public async Task SubmitAuditAsync(string id)
    {
        var audit = await _unitOfWork.Audits.GetByIdWithItemsAsync(id);
        if (audit == null) throw new NotFoundException("Audit not found");

        // Item opsional (tidak mandatori) boleh dikosongkan.
        var uncheckedItems = audit.Items.Where(i => i.IsMandatory && i.Status == null).ToList();
        if (uncheckedItems.Any())
            throw new ValidationException($"{uncheckedItems.Count} items belum dicek!");

        var failWithoutNote = audit.Items
            .Where(i => i.Status == AuditItemStatus.Fail && string.IsNullOrWhiteSpace(i.Note))
            .ToList();
        if (failWithoutNote.Any())
            throw new ValidationException("Catatan wajib diisi untuk item FAIL!");

        // Setiap temuan FAIL (mandatori) harus punya tanggal rencana follow up.
        var failWithoutDate = audit.Items
            .Where(i => i.IsMandatory && i.Status == AuditItemStatus.Fail && !i.FollowUpDate.HasValue)
            .ToList();
        if (failWithoutDate.Any())
            throw new ValidationException($"Tanggal follow up wajib diisi untuk {failWithoutDate.Count} item FAIL!");

        audit.Status = AuditStatus.Completed;
        audit.CompletedAt = DateTime.UtcNow;

        await _unitOfWork.SaveChangesAsync();
    }

    public async Task SaveDraftAsync(string id)
    {
        var audit = await _unitOfWork.Audits.GetByIdWithItemsAsync(id);
        if (audit == null) throw new NotFoundException("Audit not found");
        if (audit.Status == AuditStatus.Completed)
            throw new ValidationException("Audit sudah selesai dan tidak dapat diubah kembali ke draft.");

        audit.Status = AuditStatus.Draft;
        await _unitOfWork.SaveChangesAsync();
    }

    public async Task<IReadOnlyList<string>> DeleteDraftAuditAsync(string id)
    {
        var audit = await _unitOfWork.Audits.GetByIdWithItemsAsync(id);
        if (audit == null) throw new NotFoundException("Audit not found");
        if (audit.Status != AuditStatus.Draft)
            throw new ValidationException("Hanya audit berstatus draft yang dapat dihapus.");

        // Collect photo files so the caller can remove them from disk after the
        // database rows are gone (items & photos cascade-delete with the audit).
        var photos = audit.Items
            .SelectMany(i => i.Photos)
            .Select(p => p.PhotoUrl)
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .ToList();

        await _unitOfWork.Audits.DeleteAsync(audit);
        await _unitOfWork.SaveChangesAsync();
        return photos;
    }

    public async Task<TenantHistory> GetTenantHistoryAsync(int tenantId)
    {
        return await _unitOfWork.Audits.GetTenantHistoryAsync(tenantId);
    }

    public async Task<ExcelReportDto> GetExcelReportAsync(string? status, string? type, string? search, DateTime? from = null, DateTime? to = null, string? result = null)
    {
        var audits = FilterByResult(await _unitOfWork.Audits.GetFilteredAsync(status, type, search, from, to), result);

        var rows = new List<ExcelReportRow>();
        int no = 1;

        foreach (var audit in audits)
        {
            var (total, pass, fail) = AuditScoring.Count(audit.Items);
            var rate = AuditScoring.Rate(pass, total);

            var failNotes = string.Join("; ", AuditScoring.Scored(audit.Items)
                .Where(i => i.Status == AuditItemStatus.Fail && !string.IsNullOrEmpty(i.Note))
                .Select(i => i.Note));

            rows.Add(new ExcelReportRow
            {
                No = no++,
                TenantName = audit.Tenant?.Name ?? string.Empty,
                UsesGas = audit.Tenant?.UsesGas ?? false,
                Date = audit.Date,
                PicName = audit.Pic?.Name ?? string.Empty,
                Status = audit.Status.ToString(),
                TotalItems = total,
                PassItems = pass,
                FailItems = fail,
                PassRate = rate,
                FailNotes = failNotes
            });
        }

        var totalItems = rows.Sum(r => r.TotalItems);
        var totalPass = rows.Sum(r => r.PassItems);

        return new ExcelReportDto
        {
            Rows = rows,
            Summary = new ExcelReportSummary
            {
                AveragePassRate = totalItems > 0 ? Math.Round((double)totalPass / totalItems * 100, 0) : 0,
                TotalItems = totalItems,
                TotalPass = totalPass,
                TotalFail = rows.Sum(r => r.FailItems),
                TenantCount = rows.Count
            }
        };
    }

    public async Task<byte[]> ExportExcelAsync(string? status, string? type, string? search, string? uploadsFolder = null, DateTime? from = null, DateTime? to = null, string? result = null)
    {
        var audits = FilterByResult(await _unitOfWork.Audits.GetFilteredAsync(status, type, search, from, to), result);
        return ExcelBuilder.Build(audits, uploadsFolder);
    }

    // result: all | pass (100%) | fail (< 100%). Pass rate dihitung dari item mandatori saja.
    private static IEnumerable<Audit> FilterByResult(IEnumerable<Audit> audits, string? result)
    {
        if (string.IsNullOrEmpty(result) || result == "all") return audits;
        bool wantPass = string.Equals(result, "pass", StringComparison.OrdinalIgnoreCase);
        bool wantFail = string.Equals(result, "fail", StringComparison.OrdinalIgnoreCase);
        if (!wantPass && !wantFail) return audits;

        return audits.Where(a =>
        {
            // Tepat 100% = tidak ada item Fail (Rate dibulatkan, jadi 99,5% tidak boleh dianggap Pass).
            var (total, pass, fail) = AuditScoring.Count(a.Items);
            bool isPass = total > 0 && fail == 0 && pass == total;
            return wantPass ? isPass : !isPass;
        }).ToList();
    }

    // ---------------------------------------------------------------- Follow up

    public async Task<IEnumerable<FollowUpAuditSummary>> GetFollowUpAuditsAsync()
    {
        var audits = await _unitOfWork.Audits.GetCompletedForFollowUpAsync();
        var stats = (await _unitOfWork.Audits.GetFollowUpStatsAsync()).ToDictionary(s => s.AuditId);

        var rows = new List<FollowUpAuditSummary>();
        foreach (var a in audits)
        {
            var (total, pass, fail) = AuditScoring.Count(a.Items);
            stats.TryGetValue(a.Id, out var st);

            // Tampilkan hanya audit yang belum 100% atau sudah pernah di-follow up (untuk riwayat).
            if (fail == 0 && st == null) continue;

            var openDates = AuditScoring.Scored(a.Items)
                .Where(i => i.Status == AuditItemStatus.Fail && i.FollowUpDate.HasValue)
                .Select(i => i.FollowUpDate!.Value.Date)
                .ToList();

            rows.Add(new FollowUpAuditSummary
            {
                Id = a.Id,
                Date = a.Date,
                TenantId = a.TenantId,
                TenantName = a.Tenant?.Name ?? string.Empty,
                PicName = a.Pic?.Name ?? string.Empty,
                IsGas = a.IsGas,
                TotalItems = total,
                PassCount = pass,
                FailCount = fail,
                PassRate = AuditScoring.Rate(pass, total),
                FollowUpCount = st?.Count ?? 0,
                LastFollowUpAt = st?.LastAt,
                NextTargetDate = openDates.Count > 0 ? openDates.Min() : (DateTime?)null,
                OverdueCount = openDates.Count(d => d < DateTime.Today)
            });
        }
        return rows.OrderByDescending(r => r.Date).ToList();
    }

    public async Task<FollowUpDetailResponse?> GetFollowUpDetailAsync(string auditId)
    {
        var audit = await _unitOfWork.Audits.GetByIdForFollowUpAsync(auditId);
        if (audit == null) return null;

        var (total, pass, fail) = AuditScoring.Count(audit.Items);

        return new FollowUpDetailResponse
        {
            Id = audit.Id,
            Date = audit.Date,
            TenantId = audit.TenantId,
            TenantName = audit.Tenant?.Name ?? string.Empty,
            PicId = audit.PicId,
            PicName = audit.Pic?.Name ?? string.Empty,
            IsGas = audit.IsGas,
            TotalItems = total,
            PassCount = pass,
            FailCount = fail,
            PassRate = AuditScoring.Rate(pass, total),
            // Item yang masih FAIL, serta item yang pernah di-follow up (riwayat tetap terlihat).
            Items = audit.Items
                .Where(i => i.IsMandatory && (i.Status == AuditItemStatus.Fail || i.FollowUps.Any()))
                .Select(i => new FollowUpItemResponse
                {
                    Id = i.Id,
                    TemplateId = i.TemplateId,
                    Category = i.Category,
                    Name = i.Name,
                    Status = i.Status?.ToString().ToUpper() ?? string.Empty,
                    Note = i.Note,
                    TargetDate = i.FollowUpDate,
                    IsOverdue = i.Status == AuditItemStatus.Fail && i.FollowUpDate.HasValue && i.FollowUpDate.Value.Date < DateTime.Today,
                    Photos = i.Photos.Select(p => $"/api/audits/photos/{p.Id}").ToList(),
                    FollowUps = i.FollowUps.Select(FollowUpResponse.FromEntity).ToList()
                })
                .ToList()
        };
    }

    public async Task<FollowUpResponse> AddFollowUpAsync(string auditId, int auditItemId, int picId, AddFollowUpRequest request)
    {
        if (request == null) throw new ValidationException("Data follow up tidak boleh kosong.");

        var audit = await _unitOfWork.Audits.GetByIdWithItemsAsync(auditId);
        if (audit == null) throw new NotFoundException("Audit not found");
        if (audit.Status != AuditStatus.Completed)
            throw new ValidationException("Follow up hanya dapat dilakukan pada audit yang sudah selesai.");

        var item = audit.Items.FirstOrDefault(i => i.Id == auditItemId);
        if (item == null) throw new NotFoundException("Item not found");
        if (!item.IsMandatory)
            throw new ValidationException("Item opsional tidak masuk perhitungan nilai, tidak memerlukan follow up.");
        if (item.Status != AuditItemStatus.Fail)
            throw new ValidationException("Item ini sudah lulus, tidak memerlukan follow up.");

        AuditItemStatus result;
        switch (request.Result?.Trim().ToLowerInvariant())
        {
            case "pass": result = AuditItemStatus.Pass; break;
            case "fail": result = AuditItemStatus.Fail; break;
            default: throw new ValidationException("Hasil follow up harus Pass atau Fail.");
        }

        if (string.IsNullOrWhiteSpace(request.Note))
            throw new ValidationException("Catatan follow up wajib diisi.");

        var date = request.Date ?? DateTime.Now;
        if (date.Date < audit.Date.Date)
            throw new ValidationException("Tanggal follow up tidak boleh sebelum tanggal audit.");

        var pic = await _unitOfWork.Users.GetByIdAsync(picId);
        if (pic == null) throw new ValidationException("PIC follow up tidak ditemukan.");

        var followUp = new AuditFollowUp
        {
            AuditItemId = item.Id,
            Date = date,
            PicId = picId,
            Result = result,
            Note = request.Note.Trim()
        };
        foreach (var photo in (request.Photos ?? new List<string>()).Where(p => !string.IsNullOrWhiteSpace(p)))
            followUp.Photos.Add(new AuditFollowUpPhoto { PhotoUrl = photo });

        // Riwayat selalu tersimpan; bila lulus, nilai item (dan skor audit) ikut berubah.
        item.FollowUps.Add(followUp);
        if (result == AuditItemStatus.Pass)
            item.Status = AuditItemStatus.Pass;

        await _unitOfWork.SaveChangesAsync();

        followUp.Pic = pic;
        return FollowUpResponse.FromEntity(followUp);
    }

    public async Task<string?> GetFollowUpPhotoUrlAsync(int photoId)
        => await _unitOfWork.Audits.GetFollowUpPhotoUrlAsync(photoId);

    // ---------------------------------------------------------------- Laporan follow up

    public async Task<FollowUpReportDto> GetFollowUpReportAsync(string? status, string? type, string? search, DateTime? from, DateTime? to)
        => (await BuildFollowUpReportAsync(status, type, search, from, to, includePhotos: false)).Report;

    // photos: kunci = FollowUpReportRow.No; hanya terisi bila includePhotos (untuk export Excel).
    private async Task<(FollowUpReportDto Report, Dictionary<int, FollowUpRowPhotos> Photos)> BuildFollowUpReportAsync(
        string? status, string? type, string? search, DateTime? from, DateTime? to, bool includePhotos)
    {
        var audits = await _unitOfWork.Audits.GetCompletedForFollowUpReportAsync(type, search, from, to, includePhotos);
        var today = DateTime.Today;

        var rows = new List<FollowUpReportRow>();
        var rowPhotos = new Dictionary<FollowUpReportRow, FollowUpRowPhotos>();
        foreach (var a in audits.OrderByDescending(a => a.Date))
        {
            // Temuan = item mandatori yang Fail, atau yang pernah di-follow up (kini sudah lulus).
            var findings = a.Items
                .Where(i => i.IsMandatory && (i.Status == AuditItemStatus.Fail || i.FollowUps.Any()))
                .OrderBy(i => i.Category).ThenBy(i => i.Id);

            foreach (var i in findings)
            {
                var fus = i.FollowUps.OrderBy(f => f.CreatedAt).ToList();
                var last = fus.LastOrDefault();
                var target = i.FollowUpDate?.Date;
                var resolved = i.Status == AuditItemStatus.Pass;
                var resolvedFu = resolved ? fus.LastOrDefault(f => f.Result == AuditItemStatus.Pass) : null;

                DateTime? resolvedDate = resolvedFu?.Date.Date;
                var overdue = !resolved && target.HasValue && target.Value < today;

                var reportRow = new FollowUpReportRow
                {
                    AuditId = a.Id,
                    TenantId = a.TenantId,
                    TenantName = a.Tenant?.Name ?? string.Empty,
                    IsGas = a.IsGas,
                    AuditDate = a.Date,
                    AuditPicName = a.Pic?.Name ?? string.Empty,
                    Category = i.Category,
                    ItemName = i.Name,
                    Finding = i.Note ?? string.Empty,
                    TargetDate = target,
                    Status = resolved ? "RESOLVED" : overdue ? "OVERDUE" : "OPEN",
                    DaysOverdue = overdue ? (today - target!.Value).Days : 0,
                    FollowUpCount = fus.Count,
                    LastFollowUpDate = last?.Date.Date,
                    LastFollowUpBy = last?.Pic?.Name ?? string.Empty,
                    LastFollowUpResult = last?.Result.ToString().ToUpper() ?? string.Empty,
                    LastFollowUpNote = last?.Note ?? string.Empty,
                    ResolvedDate = resolvedDate,
                    DaysToResolve = resolvedDate.HasValue ? Math.Max(0, (resolvedDate.Value - a.Date.Date).Days) : (int?)null,
                    ResolvedLate = resolvedDate.HasValue && target.HasValue && resolvedDate.Value > target.Value
                };
                rows.Add(reportRow);

                if (includePhotos)
                {
                    rowPhotos[reportRow] = new FollowUpRowPhotos
                    {
                        Finding = i.Photos.OrderBy(p => p.Id).Select(p => p.PhotoUrl).ToList(),
                        FollowUp = last?.Photos.OrderBy(p => p.Id).Select(p => p.PhotoUrl).ToList() ?? new List<string>()
                    };
                }
            }
        }

        switch (status?.Trim().ToLowerInvariant())
        {
            case "unresolved": rows = rows.Where(r => r.Status != "RESOLVED").ToList(); break;
            case "overdue":    rows = rows.Where(r => r.Status == "OVERDUE").ToList(); break;
            case "resolved":   rows = rows.Where(r => r.Status == "RESOLVED").ToList(); break;
        }

        for (int n = 0; n < rows.Count; n++) rows[n].No = n + 1;
        var photosByNo = new Dictionary<int, FollowUpRowPhotos>();
        foreach (var r in rows)
            if (rowPhotos.TryGetValue(r, out var ph)) photosByNo[r.No] = ph;

        var resolvedRows = rows.Where(r => r.Status == "RESOLVED").ToList();
        var withDays = resolvedRows.Where(r => r.DaysToResolve.HasValue).ToList();

        var dto = new FollowUpReportDto
        {
            Rows = rows,
            Summary = new FollowUpReportSummary
            {
                TotalFindings = rows.Count,
                Resolved = resolvedRows.Count,
                Open = rows.Count(r => r.Status == "OPEN"),
                Overdue = rows.Count(r => r.Status == "OVERDUE"),
                ResolvedLate = resolvedRows.Count(r => r.ResolvedLate),
                ResolutionRate = rows.Count > 0 ? Math.Round((double)resolvedRows.Count / rows.Count * 100, 0) : 0,
                AverageDaysToResolve = withDays.Count > 0 ? Math.Round(withDays.Average(r => r.DaysToResolve!.Value), 1) : 0,
                TenantCount = rows.Select(r => r.TenantId).Distinct().Count(),
                TotalFollowUps = rows.Sum(r => r.FollowUpCount)
            }
        };
        return (dto, photosByNo);
    }

    public async Task<byte[]> ExportFollowUpReportAsync(string? status, string? type, string? search, DateTime? from, DateTime? to, string? uploadsFolder = null)
    {
        var (report, photos) = await BuildFollowUpReportAsync(status, type, search, from, to, includePhotos: true);

        var statusText = status?.Trim().ToLowerInvariant() switch
        {
            "unresolved" => "Belum selesai",
            "overdue"    => "Terlambat",
            "resolved"   => "Selesai",
            _            => "Semua"
        };
        var typeText = type == "gas" ? "Dengan Gas" : type == "nogas" ? "Tanpa Gas" : "Semua";
        var parts = new List<string> { $"Status: {statusText}", $"Tipe: {typeText}" };
        if (!string.IsNullOrWhiteSpace(search)) parts.Add($"Tenant: {search.Trim()}");
        if (from.HasValue || to.HasValue)
            parts.Add($"Tanggal audit: {(from.HasValue ? from.Value.ToString("dd/MM/yyyy") : "-")} s/d {(to.HasValue ? to.Value.ToString("dd/MM/yyyy") : "-")}");

        return FollowUpReportExcelBuilder.Build(report, string.Join(" | ", parts), photos, uploadsFolder);
    }

    // ── Laporan gabungan: hasil audit + follow up ────────────────────────────────

    public async Task<AuditFollowUpReportDto> GetAuditFollowUpReportAsync(string? status, string? type, string? search, DateTime? from, DateTime? to)
        => (await BuildAuditFollowUpReportAsync(status, type, search, from, to, includePhotos: false)).Report;

    // Foto disimpan terpisah dari DTO (hanya untuk export Excel) agar JSON laporan tidak membengkak.
    private async Task<(AuditFollowUpReportDto Report, AuditFollowUpPhotoMap Photos)> BuildAuditFollowUpReportAsync(
        string? status, string? type, string? search, DateTime? from, DateTime? to, bool includePhotos)
    {
        var audits = await _unitOfWork.Audits.GetCompletedForFollowUpReportAsync(type, search, from, to, includePhotos);
        var today = DateTime.Today;
        var rows = new List<AuditFollowUpReportRow>();
        var photoMap = new AuditFollowUpPhotoMap();

        foreach (var a in audits.OrderByDescending(a => a.Date))
        {
            var scored = AuditScoring.Scored(a.Items).ToList();
            // Temuan = item mandatori yang Fail saat audit: masih Fail, atau sudah Pass karena follow up.
            var findingItems = scored
                .Where(i => i.Status == AuditItemStatus.Fail || i.FollowUps.Any())
                .OrderBy(i => i.Category).ThenBy(i => i.Id).ToList();

            var items = new List<AuditFollowUpFinding>();
            foreach (var i in findingItems)
            {
                var fus = i.FollowUps.OrderBy(f => f.CreatedAt).ToList();
                var target = i.FollowUpDate?.Date;
                var resolved = i.Status == AuditItemStatus.Pass;
                var resolvedFu = resolved ? fus.LastOrDefault(f => f.Result == AuditItemStatus.Pass) : null;
                var resolvedDate = resolvedFu?.Date.Date;
                var overdue = !resolved && target.HasValue && target.Value < today;

                var finding = new AuditFollowUpFinding
                {
                    Category = i.Category,
                    ItemName = i.Name,
                    Finding = i.Note ?? string.Empty,
                    TargetDate = target,
                    Status = resolved ? "RESOLVED" : overdue ? "OVERDUE" : "OPEN",
                    DaysOverdue = overdue ? (today - target!.Value).Days : 0,
                    ResolvedLate = resolvedDate.HasValue && target.HasValue && resolvedDate.Value > target.Value,
                    FollowUps = fus.Select(f => new AuditFollowUpEvent
                    {
                        Date = f.Date.Date,
                        By = f.Pic?.Name ?? string.Empty,
                        Result = f.Result.ToString().ToUpper(),
                        Note = f.Note ?? string.Empty
                    }).ToList()
                };
                items.Add(finding);

                if (includePhotos)
                {
                    photoMap.Finding[finding] = i.Photos.OrderBy(p => p.Id).Select(p => p.PhotoUrl).ToList();
                    // finding.FollowUps mengikuti urutan fus (Select mempertahankan urutan).
                    for (int k = 0; k < fus.Count; k++)
                        photoMap.Event[finding.FollowUps[k]] = fus[k].Photos.OrderBy(p => p.Id).Select(p => p.PhotoUrl).ToList();
                }
            }

            var total = scored.Count;
            var passNow = scored.Count(i => i.Status == AuditItemStatus.Pass);
            var findings = items.Count;
            var resolvedCount = items.Count(f => f.Status == "RESOLVED");
            var overdueCount = items.Count(f => f.Status == "OVERDUE");
            var openCount = items.Count(f => f.Status == "OPEN");
            var lastFu = items.SelectMany(f => f.FollowUps).Select(f => (DateTime?)f.Date).OrderByDescending(d => d).FirstOrDefault();

            rows.Add(new AuditFollowUpReportRow
            {
                AuditId = a.Id,
                TenantId = a.TenantId,
                TenantName = a.Tenant?.Name ?? string.Empty,
                IsGas = a.IsGas,
                AuditDate = a.Date,
                PicName = a.Pic?.Name ?? string.Empty,
                TotalItems = total,
                Findings = findings,
                InitialRate = AuditScoring.Rate(total - findings, total, 1),
                CurrentRate = AuditScoring.Rate(passNow, total, 1),
                Resolved = resolvedCount,
                Open = openCount,
                Overdue = overdueCount,
                FollowUpCount = items.Sum(f => f.FollowUps.Count),
                LastFollowUpDate = lastFu,
                Status = findings == 0 ? "CLEAN" : overdueCount > 0 ? "OVERDUE" : openCount > 0 ? "OPEN" : "RESOLVED",
                Items = items
            });
        }

        switch (status?.Trim().ToLowerInvariant())
        {
            case "findings":   rows = rows.Where(r => r.Findings > 0).ToList(); break;
            case "unresolved": rows = rows.Where(r => r.Open + r.Overdue > 0).ToList(); break;
            case "overdue":    rows = rows.Where(r => r.Overdue > 0).ToList(); break;
            case "clean":      rows = rows.Where(r => r.Findings == 0).ToList(); break;
        }

        for (int n = 0; n < rows.Count; n++) rows[n].No = n + 1;

        var rated = rows.Where(r => r.TotalItems > 0).ToList();
        var dto = new AuditFollowUpReportDto
        {
            Rows = rows,
            Summary = new AuditFollowUpReportSummary
            {
                Audits = rows.Count,
                CleanAudits = rows.Count(r => r.Findings == 0),
                AuditsWithFindings = rows.Count(r => r.Findings > 0),
                Findings = rows.Sum(r => r.Findings),
                Resolved = rows.Sum(r => r.Resolved),
                Open = rows.Sum(r => r.Open),
                Overdue = rows.Sum(r => r.Overdue),
                AverageInitialRate = rated.Count > 0 ? Math.Round(rated.Average(r => r.InitialRate), 1) : 0,
                AverageCurrentRate = rated.Count > 0 ? Math.Round(rated.Average(r => r.CurrentRate), 1) : 0
            }
        };
        return (dto, photoMap);
    }

    public async Task<byte[]> ExportAuditFollowUpReportAsync(string? status, string? type, string? search, DateTime? from, DateTime? to, string? uploadsFolder = null)
    {
        var (report, photos) = await BuildAuditFollowUpReportAsync(status, type, search, from, to, includePhotos: true);

        var statusText = status?.Trim().ToLowerInvariant() switch
        {
            "findings"   => "Ada temuan",
            "unresolved" => "Temuan belum selesai",
            "overdue"    => "Ada yang terlambat",
            "clean"      => "Tanpa temuan",
            _            => "Semua"
        };
        var typeText = type == "gas" ? "Dengan Gas" : type == "nogas" ? "Tanpa Gas" : "Semua";
        var parts = new List<string> { $"Status: {statusText}", $"Tipe: {typeText}" };
        if (!string.IsNullOrWhiteSpace(search)) parts.Add($"Tenant: {search.Trim()}");
        if (from.HasValue || to.HasValue)
            parts.Add($"Tanggal audit: {(from.HasValue ? from.Value.ToString("dd/MM/yyyy") : "-")} s/d {(to.HasValue ? to.Value.ToString("dd/MM/yyyy") : "-")}");

        return AuditFollowUpReportExcelBuilder.Build(report, string.Join(" | ", parts), photos, uploadsFolder);
    }
}
