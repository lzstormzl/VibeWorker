using System.Net;
using System.Net.Mail;
using System.Text;
using System.Text.RegularExpressions;
using VibeWorkers.Models;

namespace VibeWorkers.Services;

public static class LockEmailService
{
    private static readonly Regex EmailRegex = new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static bool IsValidEmail(string? email) =>
        !string.IsNullOrWhiteSpace(email) && EmailRegex.IsMatch(email.Trim());

    public static string CleanAppPassword(string? appPassword) =>
        string.IsNullOrEmpty(appPassword) ? string.Empty : appPassword.Replace(" ", "").Replace("-", "").Trim();

    public static Task SendUnlockPasswordAsync(
        string senderEmail,
        string appPassword,
        string recoveryEmail,
        string password,
        IEnumerable<ActiveLockItem> items)
    {
        return Task.Run(() =>
        {
            string cleanSender = senderEmail.Trim();
            string cleanPass = CleanAppPassword(appPassword);
            string cleanRecipient = recoveryEmail.Trim();

            if (!IsValidEmail(cleanSender))
                throw new InvalidOperationException("Invalid sender Gmail address.");
            if (string.IsNullOrEmpty(cleanPass))
                throw new InvalidOperationException("Google App Password (16 characters) is not configured.");
            if (!IsValidEmail(cleanRecipient))
                throw new InvalidOperationException("Invalid recovery email address.");

            var itemsHtml = new StringBuilder();
            foreach (var item in items)
            {
                if (!item.IsUnlocked)
                {
                    string name = WebUtility.HtmlEncode(item.DisplayName);
                    string path = WebUtility.HtmlEncode(item.Path);
                    TimeSpan rem = item.Remaining;
                    string remStr = $"{(int)rem.TotalHours:00}:{rem.Minutes:00}:{rem.Seconds:00}";
                    itemsHtml.Append(
                        $"<li style='margin:6px 0;color:#d4d4d4;'><strong>{name}</strong> <span style='color:#8e8e8e;font-size:12px;'>({path})</span> &mdash; remaining <strong style='color:#f08a8a;'>{remStr}</strong></li>");
                }
            }

            string encodedPass = WebUtility.HtmlEncode(password);
            string nowStr = DateTime.Now.ToString("HH:mm:ss dd/MM/yyyy");

            string htmlBody =
                "<!DOCTYPE html><html><body style='margin:0;padding:24px;background:#0f0f0f;font-family:Segoe UI,Arial,sans-serif;color:#e6e6e6;'>" +
                "<div style='max-width:540px;margin:0 auto;background:#1a1a1a;border:1px solid #2e2e2e;border-radius:6px;padding:28px;'>" +
                "<h2 style='margin:0 0 6px 0;color:#48d4df;'>VibeWorkers Lock Apps &mdash; Unlock Password</h2>" +
                $"<p style='margin:0 0 18px 0;color:#8e8e8e;font-size:12.5px;'>Requested at {nowStr}</p>" +
                "<p style='margin:0 0 12px 0;color:#d4d4d4;font-size:13.5px;'>Use the 15-character random password below to unlock your active Lock Apps session:</p>" +
                "<div style='background:#0f0f0f;border:1px solid #48d4df;border-radius:4px;padding:18px;text-align:center;margin:16px 0 22px 0;'>" +
                $"<span style='font-family:Consolas,Courier New,monospace;font-size:24px;font-weight:bold;letter-spacing:2px;color:#48d4df;user-select:all;'>{encodedPass}</span>" +
                "</div>" +
                "<p style='margin:0 0 8px 0;color:#a0a0a0;font-size:12.5px;'>Currently locked targets:</p>" +
                $"<ul style='padding-left:20px;margin:0 0 18px 0;'>{itemsHtml}</ul>" +
                "<p style='margin:0;color:#6e6e6e;font-size:11.5px;'>This password is valid for the current lock session only. Requesting a resend immediately invalidates previous codes.</p>" +
                "</div></body></html>";

            using var msg = new MailMessage
            {
                From = new MailAddress(cleanSender, "VibeWorkers Lock Apps"),
                Subject = $"[VibeWorkers Lock Apps] Unlock Password ({DateTime.Now:HH:mm})",
                Body = htmlBody,
                IsBodyHtml = true,
                BodyEncoding = Encoding.UTF8,
                SubjectEncoding = Encoding.UTF8
            };
            msg.To.Add(new MailAddress(cleanRecipient));

            using var smtp = new SmtpClient("smtp.gmail.com", 587)
            {
                EnableSsl = true,
                DeliveryMethod = SmtpDeliveryMethod.Network,
                UseDefaultCredentials = false,
                Credentials = new NetworkCredential(cleanSender, cleanPass),
                Timeout = 20000
            };
            smtp.Send(msg);
        });
    }

    public static Task SendTestEmailAsync(string senderEmail, string appPassword, string recoveryEmail)
    {
        return Task.Run(() =>
        {
            string cleanSender = senderEmail.Trim();
            string cleanPass = CleanAppPassword(appPassword);
            string cleanRecipient = recoveryEmail.Trim();

            if (!IsValidEmail(cleanSender))
                throw new InvalidOperationException("Invalid sender Gmail address.");
            if (string.IsNullOrEmpty(cleanPass))
                throw new InvalidOperationException("Google App Password (16 characters) is required.");
            if (!IsValidEmail(cleanRecipient))
                throw new InvalidOperationException("Invalid recovery email address.");

            string nowStr = DateTime.Now.ToString("HH:mm:ss dd/MM/yyyy");
            string htmlBody =
                "<!DOCTYPE html><html><body style='margin:0;padding:24px;background:#0f0f0f;font-family:Segoe UI,Arial,sans-serif;color:#e6e6e6;'>" +
                "<div style='max-width:520px;margin:0 auto;background:#1a1a1a;border:1px solid #2e2e2e;border-radius:6px;padding:24px;'>" +
                "<h2 style='margin:0 0 10px 0;color:#2d9e5b;'>VibeWorkers Lock Apps &mdash; Gmail SMTP Connected!</h2>" +
                $"<p style='color:#d4d4d4;font-size:13.5px;'>Test email sent from <strong>{WebUtility.HtmlEncode(cleanSender)}</strong> at {nowStr}.</p>" +
                "<p style='color:#8e8e8e;font-size:12.5px;'>Your Gmail SMTP connection is working properly. When you click Unlock during an active lock session, a random 15-character password will be delivered to this recovery address.</p>" +
                "</div></body></html>";

            using var msg = new MailMessage
            {
                From = new MailAddress(cleanSender, "VibeWorkers Lock Apps"),
                Subject = "[VibeWorkers Lock Apps] Gmail SMTP Test Successful",
                Body = htmlBody,
                IsBodyHtml = true,
                BodyEncoding = Encoding.UTF8,
                SubjectEncoding = Encoding.UTF8
            };
            msg.To.Add(new MailAddress(cleanRecipient));

            using var smtp = new SmtpClient("smtp.gmail.com", 587)
            {
                EnableSsl = true,
                DeliveryMethod = SmtpDeliveryMethod.Network,
                UseDefaultCredentials = false,
                Credentials = new NetworkCredential(cleanSender, cleanPass),
                Timeout = 20000
            };
            smtp.Send(msg);
        });
    }
}
