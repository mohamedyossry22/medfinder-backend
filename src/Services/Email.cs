using System.Net;
using System.Net.Mail;
using System.Text;

namespace MedFinder.Services;

public interface IAppEmailSender { Task SendAsync(string to, string subject, string body); }

/// للتطوير: بيطبع الإيميل في الـ log (زي ConsoleSmsSender). بيتستخدم لو الـ Smtp:Host فاضي.
public class ConsoleEmailSender(ILogger<ConsoleEmailSender> log) : IAppEmailSender
{
    public Task SendAsync(string to, string subject, string body)
    {
        log.LogWarning("[DEV EMAIL] to {To} | {Subject}\n{Body}", to, subject, body);
        return Task.CompletedTask;
    }
}

/// SMTP عادي. الإعدادات: Smtp:Host / Port / EnableSsl / User / Password / From.
/// الباسورد حطه في متغير بيئة (Smtp__Password) أو user-secrets، مش في appsettings.json.
public class SmtpEmailSender(IConfiguration cfg) : IAppEmailSender
{
    public async Task SendAsync(string to, string subject, string body)
    {
        using var client = new SmtpClient(cfg["Smtp:Host"], int.TryParse(cfg["Smtp:Port"], out var port) ? port : 587)
        {
            EnableSsl = !bool.TryParse(cfg["Smtp:EnableSsl"], out var ssl) || ssl,
            Credentials = new NetworkCredential(cfg["Smtp:User"], cfg["Smtp:Password"])
        };
        var from = string.IsNullOrWhiteSpace(cfg["Smtp:From"]) ? cfg["Smtp:User"]! : cfg["Smtp:From"]!;
        using var msg = new MailMessage(new MailAddress(from, "MedFinder"), new MailAddress(to))
        {
            Subject = subject, Body = body, IsBodyHtml = false,
            SubjectEncoding = Encoding.UTF8, BodyEncoding = Encoding.UTF8
        };
        await client.SendMailAsync(msg);
    }
}
