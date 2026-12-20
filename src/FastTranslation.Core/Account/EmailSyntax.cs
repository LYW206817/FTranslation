namespace FastTranslation.Core.Account;

/// <summary>注册、登录和重置密码共用的邮箱语法；两端分别执行，服务端不信任客户端的判断。</summary>
internal static class EmailSyntax
{
    internal const int MaxLength = 254;
    private const int MaxLocalLength = 64;
    private const int MaxDomainLabelLength = 63;
    private const int MinTopLevelLength = 2;

    // 仅允许常用的 ASCII 本地部分，不支持引号、国际化域名。点还要单独限制出现位置。
    private const string LocalSymbols = "!#$%&'*+/=?^_`{|}~-";

    /// <summary>保留认证接口的错误优先级：空值、超长、格式错误；通过返回 null。</summary>
    internal static string? Validate(string? email)
    {
        var address = email.AsSpan().Trim();
        if (address.IsEmpty) return "email_required";
        if (address.Length > MaxLength) return "email_too_long";

        var at = address.IndexOf('@');
        return at > 0 && IsLocalPart(address[..at]) && IsDomain(address[(at + 1)..])
            ? null
            : "email_invalid";
    }

    private static bool IsLocalPart(ReadOnlySpan<char> local)
    {
        if (local.Length > MaxLocalLength || local[0] == '.' || local[^1] == '.') return false;
        if (local.Contains("..", StringComparison.Ordinal)) return false;
        foreach (var c in local)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '.' && !LocalSymbols.Contains(c)) return false;
        }
        return true;
    }

    private static bool IsDomain(ReadOnlySpan<char> domain)
    {
        var dot = domain.LastIndexOf('.');
        if (dot <= 0) return false;
        var suffix = domain[(dot + 1)..];
        if (suffix.Length is < MinTopLevelLength or > MaxDomainLabelLength) return false;
        foreach (var c in suffix)
        {
            if (!char.IsAsciiLetter(c)) return false;
        }

        // 逐段校验，保留空标签以拒绝连续点；额外的 @ 也不可能通过标签字符检查。
        var prefix = domain[..dot];
        foreach (var range in prefix.Split('.'))
        {
            var label = prefix[range];
            if (label.Length is < 1 or > MaxDomainLabelLength || label[0] == '-' || label[^1] == '-') return false;
            foreach (var c in label)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c != '-') return false;
            }
        }
        return true;
    }
}
