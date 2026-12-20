namespace FastTranslation.Core.Account;

/// <summary>提交前拦截明显填错的邮箱，省去无效请求；服务端仍会独立校验。</summary>
public static class EmailFormat
{
    /// <summary>格式是否允许提交给服务端。</summary>
    public static bool IsValid(string? email) => EmailSyntax.Validate(email) is null;
}
