using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Services;

/// <summary>
/// Clinic location photos: validation + persistence shared by the standalone
/// photo endpoints and the clinic create/edit flows (where photos arrive in
/// the same request and must save atomically with the clinic).
/// The server NEVER fetches a photo URL — validation is shape-only, so a
/// stored URL cannot be used for SSRF from this host. Only public https URLs
/// are accepted: no http, no credentials, no non-443 port, no localhost /
/// internal names, and no IP literals at all (a public photo CDN has a DNS
/// name; an IP literal is either private/internal or unusable over https).
/// </summary>
public static class ClinicPhotos
{
    public const int MaxPerClinic = 8;
    public const int MaxUrlLength = 1000;

    public sealed record ValidationError(string Code, string Error);

    /// <summary>Validate one photo DTO. Null return = valid.</summary>
    public static ValidationError? Validate(ClinicPhotoDto dto)
    {
        if (ClinicPhotoKinds.Normalize(dto.Kind) is null)
            return new("invalid_photo_kind",
                "نوع الصورة غير صالح: Facade أو Entrance أو Landmark أو Street أو Other");
        if (string.IsNullOrWhiteSpace(dto.SourceName) || dto.SourceName.Trim().Length < 2)
            return new("photo_source_required", "مصدر الصورة مطلوب (اسم المصدر صاحب الصورة)");
        if (string.IsNullOrWhiteSpace(dto.Attribution) || dto.Attribution.Trim().Length < 2)
            return new("photo_attribution_required",
                "نسبة الصورة مطلوبة: اذكر صاحب الحقوق/المصور كما يشترط المصدر");
        if (dto.SortOrder is < 0 or > 1000)
            return new("invalid_photo_order", "ترتيب الصورة غير صالح");
        if (!IsSafePublicHttpsUrl(dto.Url))
            return new("invalid_photo_url",
                "رابط الصورة غير صالح: يلزم رابط https عام مباشر (بدون localhost أو عناوين داخلية)");
        return null;
    }

    /// <summary>Validate a whole set arriving with a clinic create/edit request.
    /// Callers run this BEFORE creating/updating anything, so one bad photo
    /// rejects the entire request atomically.</summary>
    public static ValidationError? ValidateSet(IReadOnlyCollection<ClinicPhotoDto>? photos)
    {
        if (photos is null) return null;
        if (photos.Count > MaxPerClinic)
            return new("photo_limit", $"الحد الأقصى {MaxPerClinic} صور للعيادة الواحدة");
        foreach (var photo in photos)
            if (Validate(photo) is { } error)
                return error;
        return null;
    }

    public static bool IsSafePublicHttpsUrl(string? raw) =>
        SafeImageUrl.IsSafePublicHttps(raw, blockRightsHosts: true);

    public static ClinicPhoto ToEntity(int clinicId, ClinicPhotoDto dto, int fallbackSortOrder) => new()
    {
        ClinicID = clinicId,
        Url = dto.Url.Trim(),
        SourceName = dto.SourceName.Trim(),
        Attribution = dto.Attribution.Trim(),
        CaptionAr = string.IsNullOrWhiteSpace(dto.CaptionAr) ? null : dto.CaptionAr.Trim(),
        CaptionEn = string.IsNullOrWhiteSpace(dto.CaptionEn) ? null : dto.CaptionEn.Trim(),
        Kind = ClinicPhotoKinds.Normalize(dto.Kind)!,
        SortOrder = dto.SortOrder ?? fallbackSortOrder,
        CreatedAt = DateTime.UtcNow
    };

    /// <summary>Public/management payload. `source`/`caption` mirror
    /// sourceName/captionAr for the frontend contract.</summary>
    public static object Payload(ClinicPhoto p) => new
    {
        id = p.ClinicPhotoID,
        clinicId = p.ClinicID,
        url = p.Url,
        sourceName = p.SourceName,
        source = p.SourceName,
        attribution = p.Attribution,
        captionAr = p.CaptionAr,
        captionEn = p.CaptionEn,
        caption = p.CaptionAr ?? p.CaptionEn,
        kind = p.Kind,
        sortOrder = p.SortOrder
    };

    public static async Task<List<object>> ListAsync(AppDbContext db, int clinicId) =>
        (await db.ClinicPhotos.AsNoTracking()
            .Where(p => p.ClinicID == clinicId)
            .OrderBy(p => p.SortOrder).ThenBy(p => p.ClinicPhotoID)
            .ToListAsync())
        .Select(Payload).ToList();

    /// <summary>Insert a validated set for a clinic inside the caller's
    /// transaction (clinic create/edit atomicity). SortOrder falls back to
    /// list position when omitted.</summary>
    public static void AddSet(AppDbContext db, int clinicId,
        IReadOnlyList<ClinicPhotoDto> photos)
    {
        for (var i = 0; i < photos.Count; i++)
            db.ClinicPhotos.Add(ToEntity(clinicId, photos[i], i));
    }

    /// <summary>Replace the clinic's whole photo set inside the caller's
    /// transaction (edit flow: photos sent = new set, empty list = clear).</summary>
    public static async Task ReplaceSetAsync(AppDbContext db, int clinicId,
        IReadOnlyList<ClinicPhotoDto> photos)
    {
        var existing = await db.ClinicPhotos
            .Where(p => p.ClinicID == clinicId).ToListAsync();
        db.ClinicPhotos.RemoveRange(existing);
        AddSet(db, clinicId, photos);
    }

    /// <summary>True when a sent set differs from the stored one (order and
    /// content), so the shared-clinic guard only fires on a real change.</summary>
    public static async Task<bool> SetDiffersAsync(AppDbContext db, int clinicId,
        IReadOnlyList<ClinicPhotoDto> photos)
    {
        var existing = await db.ClinicPhotos.AsNoTracking()
            .Where(p => p.ClinicID == clinicId)
            .OrderBy(p => p.SortOrder).ThenBy(p => p.ClinicPhotoID)
            .ToListAsync();
        if (existing.Count != photos.Count) return true;
        for (var i = 0; i < existing.Count; i++)
        {
            var sent = ToEntity(clinicId, photos[i], i);
            var stored = existing[i];
            if (stored.Url != sent.Url || stored.SourceName != sent.SourceName ||
                stored.Attribution != sent.Attribution ||
                stored.CaptionAr != sent.CaptionAr || stored.CaptionEn != sent.CaptionEn ||
                stored.Kind != sent.Kind || stored.SortOrder != sent.SortOrder)
                return true;
        }
        return false;
    }

    // ---- Standalone photo management (admin any clinic / doctor own clinic).
    // Callers authorize first; these methods own validation, the cap, the
    // transaction and renumbering. Audit callback records inside the tx.

    public static async Task<(int Status, object Body)> AddOneAsync(AppDbContext db,
        int clinicId, ClinicPhotoDto dto, Action<ClinicPhoto> audit)
    {
        if (Validate(dto) is { } error)
            return (400, new { error = error.Error, code = error.Code });
        await using var tx = await db.Database.BeginTransactionAsync();
        // Serialize parallel adds on the clinic row (N-06 pattern) so the
        // 8-photo cap cannot be raced past.
        await db.Clinics.Where(c => c.ClinicID == clinicId)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.UpdatedAt, c => c.UpdatedAt));
        var existing = await db.ClinicPhotos.Where(p => p.ClinicID == clinicId).ToListAsync();
        if (existing.Count >= MaxPerClinic)
        {
            await tx.RollbackAsync();
            return (409, new
            {
                error = $"الحد الأقصى {MaxPerClinic} صور للعيادة الواحدة",
                code = "photo_limit"
            });
        }
        var fallback = existing.Count == 0 ? 0 : existing.Max(p => p.SortOrder) + 1;
        var photo = ToEntity(clinicId, dto, fallback);
        db.ClinicPhotos.Add(photo);
        await db.SaveChangesAsync();
        audit(photo);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return (201, new { photo = Payload(photo), photos = await ListAsync(db, clinicId) });
    }

    public static async Task<(int Status, object Body)> DeleteOneAsync(AppDbContext db,
        int clinicId, int photoId, Action<ClinicPhoto> audit)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var photos = await db.ClinicPhotos.Where(p => p.ClinicID == clinicId)
            .OrderBy(p => p.SortOrder).ThenBy(p => p.ClinicPhotoID).ToListAsync();
        var photo = photos.FirstOrDefault(p => p.ClinicPhotoID == photoId);
        if (photo is null)
        {
            await tx.RollbackAsync();
            return (404, new { error = "الصورة غير موجودة", code = "photo_not_found" });
        }
        db.ClinicPhotos.Remove(photo);
        var order = 0;
        foreach (var remaining in photos.Where(p => p.ClinicPhotoID != photoId))
            remaining.SortOrder = order++;
        audit(photo);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return (200, new { ok = true, photos = await ListAsync(db, clinicId) });
    }

    public static async Task<(int Status, object Body)> ReorderAsync(AppDbContext db,
        int clinicId, int[]? photoIds, Action audit)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var photos = await db.ClinicPhotos.Where(p => p.ClinicID == clinicId).ToListAsync();
        if (photoIds is null || photoIds.Length != photos.Count ||
            photoIds.Distinct().Count() != photoIds.Length ||
            photos.Any(p => !photoIds.Contains(p.ClinicPhotoID)))
        {
            await tx.RollbackAsync();
            return (400, new
            {
                error = "قائمة الترتيب يجب أن تضم كل صور العيادة مرة واحدة بالترتيب المطلوب",
                code = "invalid_photo_order"
            });
        }
        for (var i = 0; i < photoIds.Length; i++)
            photos.First(p => p.ClinicPhotoID == photoIds[i]).SortOrder = i;
        audit();
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return (200, new { ok = true, photos = await ListAsync(db, clinicId) });
    }
}
