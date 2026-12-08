﻿using HygieneAudit.Domain.DTOs;
using HygieneAudit.Domain.Entities;

namespace HygieneAudit.Domain.Interfaces;

public interface IAuditRepository : IRepository<Audit>
{
    Task<Audit?> GetByIdWithItemsAsync(string id);
    // Lightweight variant for display: loads items + photo IDs only, never the photo blobs.
    Task<Audit?> GetByIdForDisplayAsync(string id);
    Task<IEnumerable<Audit>> GetByTenantIdAsync(int tenantId);
    Task<IEnumerable<Audit>> GetLatestPerTenantAsync();
    Task<IEnumerable<Audit>> GetFilteredAsync(string? status, string? type, string? search, DateTime? from = null, DateTime? to = null);
    Task<TenantHistory> GetTenantHistoryAsync(int tenantId);
    Task<IEnumerable<Audit>> GetRecentAsync(int picId, bool isAdmin, int limit = 100);
    Task<string?> GetPhotoUrlAsync(int photoId);

    // ---- Follow up ----
    // Audit COMPLETED beserta items (tanpa foto) untuk daftar Follow Up.
    Task<IEnumerable<Audit>> GetCompletedForFollowUpAsync();
    Task<IReadOnlyList<FollowUpStat>> GetFollowUpStatsAsync();
    // Detail read-only: items + riwayat follow up (+PIC, +foto) + foto audit (id saja).
    Task<Audit?> GetByIdForFollowUpAsync(string id);
    Task<string?> GetFollowUpPhotoUrlAsync(int photoId);
    // Audit COMPLETED + items + riwayat follow up (+PIC) untuk laporan follow up. Tanpa foto.
    // type: "gas" / "nogas" / null; search: nama tenant; from/to: tanggal audit (to inklusif).
    Task<IEnumerable<Audit>> GetCompletedForFollowUpReportAsync(string? type, string? search, DateTime? from, DateTime? to, bool includePhotos = false);
}
