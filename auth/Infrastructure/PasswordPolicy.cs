namespace MeowAuth.Infrastructure;

/// <summary>
/// 密码强度策略：注册 / 修改密码等「设置新密码」的入口统一调用。
///
/// <para>
/// 规则（对应审计 AUTH-06 / M9）：
/// 长度 8..128、不允许全部为数字、不允许命中常见弱口令黑名单。
/// 只做服务器端最低限度的强度约束，不要求大小写/符号组合，避免影响现有用户可用性。
/// </para>
/// </summary>
public static class PasswordPolicy
{
    /// <summary>密码最小长度。</summary>
    public const int MinLength = 8;

    /// <summary>密码最大长度（限制 PBKDF2 输入长度，避免超长输入占用 CPU）。</summary>
    public const int MaxLength = 128;

    /// <summary>
    /// 常见弱口令黑名单（大小写不敏感）。
    /// 覆盖纯数字连号 / 键盘序 / 常见英文弱口令等高频撞库字典。
    /// </summary>
    static readonly HashSet<string> WeakPasswords = new(StringComparer.OrdinalIgnoreCase)
    {
        "12345678",
        "123456789",
        "1234567890",
        "87654321",
        "00000000",
        "11111111",
        "88888888",
        "password",
        "password1",
        "password123",
        "passw0rd",
        "qwerty",
        "qwerty123",
        "qwertyuiop",
        "abc12345",
        "abc123456",
        "abcdefgh",
        "iloveyou",
        "admin123",
        "administrator",
        "letmein",
        "welcome",
        "welcome1",
        "monkey123",
        "dragon123",
        "sunshine",
        "princess",
        "football",
        "baseball",
        "1q2w3e4r",
        "1qaz2wsx",
        "zaq12wsx",
        "asdfghjkl",
        "meowmemoirs"
    };

    /// <summary>
    /// 校验密码是否满足最低强度要求。
    /// </summary>
    /// <param name="password">待设置的明文密码。</param>
    /// <returns>通过返回 null；不通过返回可直接展示给用户的中文错误文案。</returns>
    public static string? Validate(string? password)
    {
        if (string.IsNullOrWhiteSpace(password))
            return "密码不能为空";

        if (password.Length < MinLength)
            return $"密码长度至少 {MinLength} 位";

        if (password.Length > MaxLength)
            return $"密码长度不能超过 {MaxLength} 位";

        // 全部为数字（含全角数字按 char.IsDigit 判定）直接拒绝：纯数字密码是最常见的撞库目标。
        var allDigits = true;
        foreach (var ch in password)
        {
            if (!char.IsDigit(ch))
            {
                allDigits = false;
                break;
            }
        }

        if (allDigits)
            return "密码不能全部为数字，请混合字母或其他字符";

        if (WeakPasswords.Contains(password))
            return "密码过于简单，请更换更复杂的密码";

        return null;
    }
}
