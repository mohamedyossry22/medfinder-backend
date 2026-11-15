using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MedFinder.Domain;
using Microsoft.AspNetCore.Identity;

namespace MedFinder.Services;

internal sealed record ResetToken(string Hash, DateTime Expires, DateTime Created, int Attempts);

/// إعادة تعيين كلمة مرور الصيدلية بكود من 6 أرقام على الإيميل (صالح 15 دقيقة، 5 محاولات).
/// الكود بيتخزن متهشّش في AspNetUserTokens بتاع Identity، فمفيش جدول جديد.
public class PasswordResetService(UserManager<AppUser> um, IAppEmailSender mail, IConfiguration cfg, ILogger<PasswordResetService> log)
{
    private const string Provider = "MedFinder", Name = "PasswordReset";
    private const int MaxAttempts = 5;
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(15), Cooldown = TimeSpan.FromSeconds(60);

    private string Hash(Guid userId, string code) => Convert.ToHexString(
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(cfg["Jwt:Key"]!), Encoding.UTF8.GetBytes($"reset:{userId}:{code}")));

    private async Task<AppUser?> FindPharmacyAsync(string email)
    {
        var u = await um.FindByEmailAsync(email.Trim());
        return u != null && !u.IsBanned && await um.IsInRoleAsync(u, Roles.Pharmacy) ? u : null;
    }

    private async Task<ResetToken?> ReadAsync(AppUser u)
    {
        var raw = await um.GetAuthenticationTokenAsync(u, Provider, Name);
        if (raw == null) return null;
        try { return JsonSerializer.Deserialize<ResetToken>(raw); } catch { return null; }
    }

    private Task WriteAsync(AppUser u, ResetToken t) =>
        um.SetAuthenticationTokenAsync(u, Provider, Name, JsonSerializer.Serialize(t));

    /// من برّه بيرجع نجاح دايمًا (عشان محدش يعرف مين مسجل). الإرسال الفعلي بس لو الإيميل لصيدلية.
    public async Task RequestAsync(string email)
    {
        var u = await FindPharmacyAsync(email ?? "");
        if (u == null) return;

        var cur = await ReadAsync(u);
        if (cur != null && DateTime.UtcNow - cur.Created < Cooldown) return;   // كود واحد كل دقيقة

        var code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
        var now = DateTime.UtcNow;
        await WriteAsync(u, new ResetToken(Hash(u.Id, code), now + Ttl, now, 0));
        try
        {
            await mail.SendAsync(u.Email!, "كود إعادة تعيين كلمة المرور - MedFinder",
                $"كود إعادة تعيين كلمة المرور في MedFinder: {code}\n\n" +
                "الكود صالح لمدة 15 دقيقة.\n" +
                "لو ماطلبتش إعادة تعيين كلمة المرور تجاهل الرسالة، ومتشاركش الكود مع حد.");
        }
        catch (Exception ex) { log.LogError(ex, "Failed to send password reset email to {Email}", u.Email); }
    }

    public async Task<(bool Ok, string? Error)> ResetAsync(string email, string code, string newPassword)
    {
        var u = await FindPharmacyAsync(email ?? "");
        var t = u == null ? null : await ReadAsync(u);
        if (u == null || t == null || t.Expires <= DateTime.UtcNow) return (false, "invalid_code");

        if (t.Attempts >= MaxAttempts)
        {
            await um.RemoveAuthenticationTokenAsync(u, Provider, Name);
            return (false, "too_many_attempts");
        }

        var match = CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(t.Hash), Encoding.UTF8.GetBytes(Hash(u.Id, (code ?? "").Trim())));
        if (!match)
        {
            await WriteAsync(u, t with { Attempts = t.Attempts + 1 });
            return (false, "invalid_code");
        }

        // الباسورد الضعيف مايحرقش الكود: يقدر يجرّب تاني بباسورد أقوى
        foreach (var v in um.PasswordValidators)
            if (!(await v.ValidateAsync(um, u, newPassword ?? "")).Succeeded) return (false, "weak_password");

        u.PasswordHash = um.PasswordHasher.HashPassword(u, newPassword!);
        if (!(await um.UpdateAsync(u)).Succeeded) return (false, "reset_failed");

        await um.UpdateSecurityStampAsync(u);
        await um.ResetAccessFailedCountAsync(u);
        await um.SetLockoutEndDateAsync(u, null);   // لو الحساب كان مقفول بسبب محاولات غلط
        await um.RemoveAuthenticationTokenAsync(u, Provider, Name);
        return (true, null);
    }
}
