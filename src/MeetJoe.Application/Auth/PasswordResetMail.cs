using System.Net;
using System.Text;

namespace MeetJoe.Application.Auth;

public static class PasswordResetMail
{
    public static (string Subject, string Html) Build(string code, string desktopDeepLink)
    {
        var subject = "Reset your MeetJoe password";
        var html = new StringBuilder()
            .Append("<!DOCTYPE html><html><body style=\"font-family:Segoe UI,Helvetica,Arial,sans-serif;color:#0f172a;\">")
            .Append("<div style=\"max-width:560px;margin:0 auto;padding:24px;\">")
            .Append("<h1 style=\"font-size:22px;margin:0 0 8px;\">Reset your password</h1>")
            .Append("<p style=\"margin:0 0 16px;color:#475569;\">")
            .Append("Use this code in the MeetJoe app to choose a new password. It expires in one hour.</p>")
            .Append("<p style=\"margin:0 0 20px;font-size:28px;font-weight:700;letter-spacing:4px;font-family:ui-monospace,Menlo,Consolas,monospace;\">")
            .Append(WebUtility.HtmlEncode(code))
            .Append("</p>")
            .Append("<p style=\"margin:0 0 12px;\">")
            .Append("<a href=\"")
            .Append(WebUtility.HtmlEncode(desktopDeepLink))
            .Append("\" style=\"display:inline-block;background:#0d9488;color:#fff;text-decoration:none;padding:12px 18px;border-radius:8px;font-weight:600;\">")
            .Append("Open MeetJoe</a></p>")
            .Append("<p style=\"margin:0;color:#94a3b8;font-size:12px;\">If you did not ask to reset your password, you can ignore this email.</p>")
            .Append("</div></body></html>");
        return (subject, html.ToString());
    }
}
