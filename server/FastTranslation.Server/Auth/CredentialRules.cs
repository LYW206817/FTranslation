using FastTranslation.Core.Account;

namespace FastTranslation.Server.Auth;

/// <summary>
/// 认证接口共用的校验。集中在一处，避免注册/登录/重置各写一套而逐渐走样。
/// </summary>
public static class CredentialRules
{
    public const int MinPasswordLength = 8;
    public const int MaxPasswordLength = 128;
    public const int MaxEmailLength = EmailSyntax.MaxLength;

    /// <summary>在服务端独立验证输入，保留原有认证错误码。</summary>
    public static string? ValidateEmail(string? email) => EmailSyntax.Validate(email);

    /// <summary>验证密码是否符合长度要求，合法时返回 null。</summary>
    public static string? ValidatePassword(string? password)
    {
        if (string.IsNullOrEmpty(password))
        {
            return "password_required";
        }

        if (password.Length < MinPasswordLength)
        {
            return "password_too_short";
        }

        if (password.Length > MaxPasswordLength)
        {
            return "password_too_long";
        }

        return null;
    }
}
