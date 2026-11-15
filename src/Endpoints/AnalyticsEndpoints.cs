using System.Security.Claims;
using MedFinder.Common;
using MedFinder.Data;
using MedFinder.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MedFinder.Endpoints;

public record SeriesDto(string Key, string Name, int[] Values);
public record ChartDto(string Unit, string[] Labels, List<SeriesDto> Series);

/// تحليلات لوحة الأدمن: المستخدمين / الطلبات / الصيدليات.
/// كل الأيام بتوقيت القاهرة. الأرقام بتتحسب من الداتابيز، والتجميعات الكبيرة (أزمنة الرد، التوزيع على الأيام) بتتعمل في الذاكرة
/// على نطاق تاريخ محدود (أقصى سنة)، عشان نتجنب تعبيرات SQL بتعتمد على نسخة الـ provider.
public static class AnalyticsEndpoints
{
    private static readonly TimeZoneInfo Cairo = TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo");
    private const int ExportCap = 20000, RowsCap = 100000;

    // ───────── مساعدات التاريخ ─────────
    private static DateTime StartOfDayUtc(DateOnly d) =>
        TimeZoneInfo.ConvertTimeToUtc(d.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), Cairo);

    private static DateOnly TodayCairo() => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Cairo));

    /// فترة [From, To) بتوقيت القاهرة. من غير مدخلات: آخر defaultDays يوم. أقصى مدة 366 يوم.
    private static (DateTime From, DateTime To) Period(DateOnly? fromDate, DateOnly? toDate, int defaultDays)
    {
        var t = toDate ?? TodayCairo();
        var f = fromDate ?? t.AddDays(-(Math.Max(1, defaultDays) - 1));
        if (f > t) (f, t) = (t, f);
        if (t.DayNumber - f.DayNumber > 366) f = t.AddDays(-366);
        return (StartOfDayUtc(f), StartOfDayUtc(t.AddDays(1)));
    }

    /// فلتر تاريخ اختياري (من غير قيمة = كل الوقت)
    private static (DateTime? From, DateTime? To) OptionalPeriod(DateOnly? fromDate, DateOnly? toDate) =>
        (fromDate == null ? (DateTime?)null : StartOfDayUtc(fromDate.Value), toDate == null ? (DateTime?)null : StartOfDayUtc(toDate.Value.AddDays(1)));

    private static string Unit(int days) => days <= 45 ? "day" : days <= 200 ? "week" : "month";

    private static DateTime BucketStart(DateTime local, string unit) => unit switch
    {
        "day" => local.Date,
        "week" => local.Date.AddDays(-(((int)local.DayOfWeek + 1) % 7)),   // الأسبوع بيبدأ السبت
        _ => new DateTime(local.Year, local.Month, 1)
    };

    private static DateTime NextBucket(DateTime d, string unit) => unit switch
    {
        "day" => d.AddDays(1), "week" => d.AddDays(7), _ => d.AddMonths(1)
    };

    private static DateTime ToLocal(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Cairo);

    private static ChartDto Chart(DateTime fromUtc, DateTime toUtc, params (string Key, string Name, IEnumerable<DateTime> Times)[] series)
    {
        var unit = Unit((int)Math.Ceiling((toUtc - fromUtc).TotalDays));
        var toLocal = ToLocal(toUtc);
        var starts = new List<DateTime>();
        for (var b = BucketStart(ToLocal(fromUtc), unit); b < toLocal; b = NextBucket(b, unit)) starts.Add(b);
        var index = starts.Select((d, i) => (d, i)).ToDictionary(x => x.d, x => x.i);

        var result = new List<SeriesDto>();
        foreach (var s in series)
        {
            var values = new int[starts.Count];
            foreach (var time in s.Times)
                if (index.TryGetValue(BucketStart(ToLocal(time), unit), out var i)) values[i]++;
            result.Add(new SeriesDto(s.Key, s.Name, values));
        }
        return new ChartDto(unit, starts.Select(d => d.ToString("yyyy-MM-dd")).ToArray(), result);
    }

    private static async Task AuditExportAsync(AppDbContext db, ClaimsPrincipal me, string what)
    {
        db.AuditLogs.Add(new AuditLog { ActorId = me.UserId(), Action = "analytics.export", EntityType = "Analytics", EntityId = Guid.Empty, Details = what });
        await db.SaveChangesAsync();
    }

    private static string? Gov(string? g) => string.IsNullOrWhiteSpace(g) ? null : g.Trim();

    private sealed record RequestRow(Guid Id, Guid DrugId, string NameEn, string NameAr, string Governorate, DateTime CreatedAt,
        DateTime ReplyDeadline, Guid UserId, bool Responded, bool Positive, bool Delivered, DateTime? First);

    public static void MapAnalytics(this WebApplication app)
    {
        var g = app.MapGroup("/api/admin/analytics").WithTags("Analytics").RequireAuthorization(p => p.RequireRole(Roles.Admin));

        // ───────── المستخدمين ─────────
        // الكروت والجدول على نفس مجموعة المستخدمين (فلتر تاريخ الانضمام + المحافظة). الرسم له مدة منفصلة (days).
        // محافظة المستخدم = محافظة آخر طلب عمله (المستخدم مابيسجلش محافظة). اللي ماعملش طلبات مالوش محافظة.
        g.MapGet("/users", async (AppDbContext db, ClaimsPrincipal me, [FromQuery(Name = "from")] DateOnly? fromDate, [FromQuery(Name = "to")] DateOnly? toDate, string? governorate, string? q,
            string? sort, int page = 1, int pageSize = 15, int days = 30, bool export = false) =>
        {
            var d30 = DateTime.UtcNow.AddDays(-30);
            var gov = Gov(governorate);
            var (f, t) = OptionalPeriod(fromDate, toDate);

            IQueryable<AppUser> UsersInRole() => db.Users.AsNoTracking().Where(u =>
                db.UserRoles.Any(ur => ur.UserId == u.Id && db.Roles.Any(r => r.Id == ur.RoleId && r.Name == Roles.User)));

            IQueryable<AppUser> ByGov(IQueryable<AppUser> s) => gov == null ? s :
                s.Where(u => db.DrugRequests.Where(r => r.UserId == u.Id).OrderByDescending(r => r.CreatedAt)
                    .Select(r => r.Governorate).FirstOrDefault() == gov);

            var users = ByGov(UsersInRole());
            if (f != null) { var fv = f.Value; users = users.Where(u => u.CreatedAt >= fv); }
            if (t != null) { var tv = t.Value; users = users.Where(u => u.CreatedAt < tv); }

            var total = await users.CountAsync();
            var requesters = await users.CountAsync(u => db.DrugRequests.Any(r => r.UserId == u.Id));
            var received = await users.CountAsync(u => db.DrugRequests.Any(r => r.UserId == u.Id && r.DeliveredTargetId != null));
            var repeaters = await users.CountAsync(u => db.DrugRequests.Count(r => r.UserId == u.Id) >= 2);
            var active30 = await users.CountAsync(u => db.DrugRequests.Any(r => r.UserId == u.Id && r.CreatedAt >= d30));
            var banned = await users.CountAsync(u => u.IsBanned);

            // الرسم: تسجيلات المستخدمين خلال آخر "days" يوم
            var (cf, ct) = Period(null, null, Math.Clamp(days, 1, 366));
            var regTimes = await ByGov(UsersInRole()).Where(u => u.CreatedAt >= cf && u.CreatedAt < ct).Select(u => u.CreatedAt).ToListAsync();
            var chart = Chart(cf, ct, ("registrations", "تسجيلات جديدة", regTimes));

            var tableSet = users;
            if (!string.IsNullOrWhiteSpace(q))
            {
                var s = $"%{q.Trim()}%";
                tableSet = tableSet.Where(u => EF.Functions.ILike(u.FullName, s) || EF.Functions.ILike(u.PhoneNumber!, s));
            }
            var rowsTotal = await tableSet.CountAsync();

            var ordered = sort switch
            {
                "requests" => tableSet.OrderByDescending(u => db.DrugRequests.Count(r => r.UserId == u.Id)).ThenByDescending(u => u.CreatedAt),
                "received" => tableSet.OrderByDescending(u => db.DrugRequests.Count(r => r.UserId == u.Id && r.DeliveredTargetId != null)).ThenByDescending(u => u.CreatedAt),
                _ => tableSet.OrderByDescending(u => u.CreatedAt)
            };
            page = Math.Max(1, page); pageSize = export ? ExportCap : Math.Clamp(pageSize, 1, 100);
            var items = await ordered.Skip(export ? 0 : (page - 1) * pageSize).Take(pageSize).Select(u => new
            {
                u.Id, u.FullName, u.PhoneNumber, u.CreatedAt, u.IsBanned, u.BanReason,
                Requests = db.DrugRequests.Count(r => r.UserId == u.Id),
                Received = db.DrugRequests.Count(r => r.UserId == u.Id && r.DeliveredTargetId != null),
                Governorate = db.DrugRequests.Where(r => r.UserId == u.Id).OrderByDescending(r => r.CreatedAt).Select(r => r.Governorate).FirstOrDefault()
            }).ToListAsync();

            if (export) await AuditExportAsync(db, me, $"users: gov={gov ?? "-"} rows={items.Count}");
            return Results.Ok(new
            {
                cards = new { total, requesters, received, repeaters, active30, banned },
                chart,
                table = new { total = rowsTotal, page, pageSize, items }
            });
        });

        // ───────── الطلبات ─────────
        g.MapGet("/requests", async (AppDbContext db, ClaimsPrincipal me, [FromQuery(Name = "from")] DateOnly? fromDate, [FromQuery(Name = "to")] DateOnly? toDate, string? governorate, string? status,
            string? q, int page = 1, int pageSize = 15, bool export = false) =>
        {
            var now = DateTime.UtcNow;
            var gov = Gov(governorate);
            var (f, t) = Period(fromDate, toDate, 30);

            var query = db.DrugRequests.AsNoTracking().Where(r => r.CreatedAt >= f && r.CreatedAt < t);
            if (gov != null) query = query.Where(r => r.Governorate == gov);

            var rows = await query.Select(r => new RequestRow(
                r.Id, r.DrugId, r.Drug.NameEn, r.Drug.NameAr, r.Governorate, r.CreatedAt, r.ReplyDeadline, r.UserId,
                r.Targets.Any(x => x.RespondedAt != null),
                r.Targets.Any(x => x.Status == TargetStatus.Available || x.Status == TargetStatus.Partial || x.Status == TargetStatus.Delivered),
                r.DeliveredTargetId != null,
                r.Targets.Where(x => x.RespondedAt != null).Min(x => x.RespondedAt)))
                .Take(RowsCap).ToListAsync();

            bool Open(RequestRow r) => !r.Responded && r.ReplyDeadline > now;       // لسه جوه مهلة الرد
            bool Missed(RequestRow r) => !r.Responded && r.ReplyDeadline <= now;    // خلصت المهلة من غير رد

            // الكروت على الفترة + المحافظة (من غير فلتر الحالة، عشان توزيع الحالات يبان)
            var total = rows.Count;
            var answered = rows.Count(r => r.Responded);
            var positive = rows.Count(r => r.Positive);
            var unavailable = rows.Count(r => r.Responded && !r.Positive);
            var unanswered = rows.Count(Missed);
            var pending = rows.Count(Open);
            var delivered = rows.Count(r => r.Delivered);
            var decided = total - pending;   // الطلبات اللي خلص وقت ردها أو اتردّ عليها
            var replySeconds = rows.Where(r => r.First != null).Select(r => (r.First!.Value - r.CreatedAt).TotalSeconds)
                .Where(s => s >= 0).OrderBy(s => s).ToList();

            var filtered = string.IsNullOrWhiteSpace(status) ? rows : rows.Where(r => status switch
            {
                "Available" => r.Positive,
                "Delivered" => r.Delivered,
                "Unavailable" => r.Responded && !r.Positive,
                "Unanswered" => Missed(r),
                "Pending" => Open(r),
                _ => true
            }).ToList();

            var chart = Chart(f, t,
                ("requests", "الطلبات", filtered.Select(r => r.CreatedAt)),
                ("answered", "تم الرد", filtered.Where(r => r.Responded).Select(r => r.CreatedAt)),
                ("available", "متوفر", filtered.Where(r => r.Positive).Select(r => r.CreatedAt)));

            var byHour = new int[24];
            foreach (var r in filtered) byHour[ToLocal(r.CreatedAt).Hour]++;

            var byGovernorate = rows.GroupBy(r => string.IsNullOrEmpty(r.Governorate) ? "غير محدد" : r.Governorate)
                .Select(x => new
                {
                    governorate = x.Key,
                    requests = x.Count(),
                    available = x.Count(r => r.Positive),
                    notFound = x.Count(r => !r.Positive && !Open(r)),
                    rate = x.Count(r => !Open(r)) == 0 ? (double?)null : Math.Round(100.0 * x.Count(r => r.Positive) / x.Count(r => !Open(r)), 1)
                }).OrderByDescending(x => x.requests).ToList();

            var drugs = filtered.GroupBy(r => r.DrugId).Select(x => new
            {
                drugId = x.Key,
                nameEn = x.First().NameEn,
                nameAr = x.First().NameAr,
                requests = x.Count(),
                available = x.Count(r => r.Positive),
                unavailable = x.Count(r => r.Responded && !r.Positive),
                unanswered = x.Count(r => !r.Responded),
                topGovernorate = x.GroupBy(r => string.IsNullOrEmpty(r.Governorate) ? "غير محدد" : r.Governorate)
                    .OrderByDescending(gg => gg.Count()).Select(gg => gg.Key).FirstOrDefault()
            });
            if (!string.IsNullOrWhiteSpace(q))
            {
                var s = q.Trim();
                drugs = drugs.Where(d => d.nameEn.Contains(s, StringComparison.OrdinalIgnoreCase) || d.nameAr.Contains(s, StringComparison.OrdinalIgnoreCase));
            }
            var ordered = drugs.OrderByDescending(d => d.requests).ThenBy(d => d.nameEn).ToList();
            page = Math.Max(1, page); pageSize = export ? ExportCap : Math.Clamp(pageSize, 1, 100);
            var items = ordered.Skip(export ? 0 : (page - 1) * pageSize).Take(pageSize).ToList();

            if (export) await AuditExportAsync(db, me, $"requests: gov={gov ?? "-"} status={status ?? "-"} rows={items.Count}");
            return Results.Ok(new
            {
                cards = new
                {
                    total, answered, available = positive, unavailable, unanswered, pending, delivered,
                    uniqueUsers = rows.Select(r => r.UserId).Distinct().Count(),
                    answerRate = decided == 0 ? (double?)null : Math.Round(100.0 * answered / decided, 1),
                    availabilityRate = decided == 0 ? (double?)null : Math.Round(100.0 * positive / decided, 1),
                    avgReplySeconds = replySeconds.Count == 0 ? (double?)null : Math.Round(replySeconds.Average()),
                    medianReplySeconds = replySeconds.Count == 0 ? (double?)null : Math.Round(replySeconds[replySeconds.Count / 2])
                },
                chart,
                byHour,
                byGovernorate,
                table = new { total = ordered.Count, page, pageSize, items },
                truncated = rows.Count >= RowsCap
            });
        });

        // ───────── الصيدليات ─────────
        // الأداء (استلم/رد/متوفر/متوسط الرد) خلال الفترة المحددة (افتراضي آخر 30 يوم). النقاط رصيد حالي.
        g.MapGet("/pharmacies", async (AppDbContext db, ClaimsPrincipal me, [FromQuery(Name = "from")] DateOnly? fromDate, [FromQuery(Name = "to")] DateOnly? toDate, string? governorate, PharmacyStatus? status,
            string? q, string? sort, int page = 1, int pageSize = 15, int days = 30, bool export = false) =>
        {
            var gov = Gov(governorate);
            var (f, t) = Period(fromDate, toDate, 30);

            var all = db.Pharmacies.AsNoTracking().AsQueryable();
            if (gov != null) all = all.Where(p => p.Governorate == gov);

            var approved = await all.CountAsync(p => p.Status == PharmacyStatus.Approved);
            var pendingJoin = await all.CountAsync(p => p.Status == PharmacyStatus.Pending);
            var suspended = await all.CountAsync(p => p.Status == PharmacyStatus.Suspended);
            var rejected = await all.CountAsync(p => p.Status == PharmacyStatus.Rejected);

            // الأداء خلال الفترة
            var tq = db.RequestTargets.AsNoTracking().Where(x => x.NotifiedAt >= f && x.NotifiedAt < t);
            if (gov != null) tq = tq.Where(x => x.Pharmacy.Governorate == gov);
            var targets = await tq.Select(x => new { x.PharmacyId, x.Status, x.NotifiedAt, x.RespondedAt }).Take(RowsCap * 2).ToListAsync();

            var allReplySeconds = targets.Where(x => x.RespondedAt != null).Select(x => (x.RespondedAt!.Value - x.NotifiedAt).TotalSeconds).Where(s => s >= 0).ToList();

            // الرسم: تسجيلات الصيدليات + اللي اتوافق عليها خلال آخر "days" يوم
            var (cf, ct) = Period(null, null, Math.Clamp(days, 1, 366));
            var joined = await all.Where(p => p.CreatedAt >= cf && p.CreatedAt < ct).Select(p => p.CreatedAt).ToListAsync();
            var approvedAt = await all.Where(p => p.Status == PharmacyStatus.Approved && p.ReviewedAt != null && p.ReviewedAt >= cf && p.ReviewedAt < ct)
                .Select(p => p.ReviewedAt!.Value).ToListAsync();
            var chart = Chart(cf, ct, ("joined", "طلبات انضمام جديدة", joined), ("approved", "تمت الموافقة", approvedAt));

            // الجدول
            var list = all;
            if (status != null) list = list.Where(p => p.Status == status);
            if (!string.IsNullOrWhiteSpace(q))
            {
                var s = $"%{q.Trim()}%";
                list = list.Where(p => EF.Functions.ILike(p.Name, s) || EF.Functions.ILike(p.Phone, s));
            }
            var pharmacies = await list.Select(p => new { p.Id, p.Name, p.Phone, p.Governorate, p.Status, p.CreatedAt }).ToListAsync();
            var points = await db.PointsLedger.AsNoTracking().GroupBy(l => l.PharmacyId)
                .Select(x => new { Id = x.Key, Sum = x.Sum(l => l.Delta) }).ToDictionaryAsync(x => x.Id, x => x.Sum);
            var perf = targets.GroupBy(x => x.PharmacyId).ToDictionary(x => x.Key, x =>
            {
                var replied = x.Where(r => r.RespondedAt != null).ToList();
                var secs = replied.Select(r => (r.RespondedAt!.Value - r.NotifiedAt).TotalSeconds).Where(s => s >= 0).ToList();
                return new
                {
                    Received = x.Count(),
                    Responded = replied.Count,
                    Available = x.Count(r => r.Status is TargetStatus.Available or TargetStatus.Partial or TargetStatus.Delivered),
                    Avg = secs.Count == 0 ? (double?)null : Math.Round(secs.Average())
                };
            });

            var rowsAll = pharmacies.Select(p =>
            {
                perf.TryGetValue(p.Id, out var s);
                return new
                {
                    id = p.Id, name = p.Name, phone = p.Phone, governorate = p.Governorate, status = p.Status, createdAt = p.CreatedAt,
                    received = s?.Received ?? 0, responded = s?.Responded ?? 0, available = s?.Available ?? 0,
                    avgReplySeconds = s?.Avg, points = points.TryGetValue(p.Id, out var pt) ? pt : 0
                };
            });
            var sorted = (sort switch
            {
                "available" => rowsAll.OrderByDescending(r => r.available),
                "received" => rowsAll.OrderByDescending(r => r.received),
                "avg" => rowsAll.OrderBy(r => r.avgReplySeconds ?? double.MaxValue),
                "points" => rowsAll.OrderByDescending(r => r.points),
                "joined" => rowsAll.OrderByDescending(r => r.createdAt),
                _ => rowsAll.OrderByDescending(r => r.responded)
            }).ThenBy(r => r.name).ToList();

            page = Math.Max(1, page); pageSize = export ? ExportCap : Math.Clamp(pageSize, 1, 100);
            var items = sorted.Skip(export ? 0 : (page - 1) * pageSize).Take(pageSize).ToList();

            if (export) await AuditExportAsync(db, me, $"pharmacies: gov={gov ?? "-"} rows={items.Count}");
            return Results.Ok(new
            {
                cards = new
                {
                    approved, pendingJoin, suspended, rejected,
                    total = approved + pendingJoin + suspended + rejected,
                    received = targets.Count,
                    responded = targets.Count(x => x.RespondedAt != null),
                    responseRate = targets.Count == 0 ? (double?)null : Math.Round(100.0 * targets.Count(x => x.RespondedAt != null) / targets.Count, 1),
                    avgReplySeconds = allReplySeconds.Count == 0 ? (double?)null : Math.Round(allReplySeconds.Average())
                },
                chart,
                table = new { total = sorted.Count, page, pageSize, items }
            });
        });
    }
}
