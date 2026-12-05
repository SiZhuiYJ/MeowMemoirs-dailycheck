using System.Security.Cryptography;

namespace MeowAuth.Infrastructure;

/// <summary>
/// 提供基于 PBKDF2 的密码哈希与验证功能。
///
/// <para>
/// 哈希串带版本与迭代次数，便于随硬件升级平滑提参：
/// 新格式为 <c>v2:{iterations}:{saltBase64}:{keyBase64}</c>；
/// 兼容旧格式 <c>{saltBase64}:{keyBase64}</c>（固定 100k 次迭代，无版本信息）。
/// 登录校验成功后调用 <see cref="NeedsRehash"/> 判断是否需要按当前参数重算。
/// </para>
/// </summary>
public static class PasswordHasher
{
    /// <summary>随机盐字节数（16B / 128bit）。</summary>
    const int SaltSize = 16;

    /// <summary>派生密钥字节数（32B / 256bit）。</summary>
    const int KeySize = 32;

    /// <summary>当前版本的迭代次数：OWASP 2023 对 PBKDF2-HMAC-SHA256 的建议值（600k）。</summary>
    public const int CurrentIterations = 600_000;

    /// <summary>旧版（无版本前缀）哈希的迭代次数，仅用于验证存量哈希。</summary>
    public const int LegacyIterations = 100_000;

    /// <summary>当前哈希格式的版本前缀。</summary>
    const string VersionPrefix = "v2";

    /// <summary>解析旧哈希时允许的最大迭代次数（防止被构造的超大迭代拖死 CPU）。</summary>
    const int MaxAcceptedIterations = 5_000_000;

    /// <summary>
    /// 计算密码哈希并返回包含版本、迭代次数与盐值的字符串表示。
    /// </summary>
    /// <param name="password">明文密码。</param>
    /// <returns><c>v2:{iterations}:{saltBase64}:{keyBase64}</c> 格式的哈希串。</returns>
    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, CurrentIterations, HashAlgorithmName.SHA256, KeySize);
        return $"{VersionPrefix}:{CurrentIterations}:{Convert.ToBase64String(salt)}:{Convert.ToBase64String(key)}";
    }

    /// <summary>
    /// 验证明文密码是否与已存储的哈希匹配（同时兼容旧版 2 段格式）。
    /// </summary>
    /// <param name="hash">存储的哈希字符串。</param>
    /// <param name="password">待验证的明文密码。</param>
    /// <returns>匹配返回 true，否则返回 false。</returns>
    public static bool Verify(string hash, string password)
    {
        if (!TryParse(hash, out var salt, out var key, out var iterations))
            return false;

        // 防御被构造的超长 salt / key（正常数据来自本服务，此处只做兜底）。
        if (salt.Length != SaltSize || key.Length != KeySize)
            return false;

        var keyToCheck = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, KeySize);
        return CryptographicOperations.FixedTimeEquals(key, keyToCheck);
    }

    /// <summary>
    /// 判断已存储的哈希是否需要按当前参数重算（旧格式 / 迭代次数低于当前版本时返回 true）。
    /// 登录成功后若返回 true，应使用本次明文密码重新 <see cref="Hash"/> 并保存。
    /// </summary>
    /// <param name="hash">存储的哈希字符串。</param>
    /// <returns>需要重算返回 true；已是当前或更高版本参数返回 false。</returns>
    public static bool NeedsRehash(string hash)
    {
        if (!TryParse(hash, out _, out _, out var iterations))
            return true;

        return iterations < CurrentIterations;
    }

    /// <summary>
    /// 解析哈希串。支持：
    /// 新格式 <c>v2:{iterations}:{saltBase64}:{keyBase64}</c>（4 段）；
    /// 旧格式 <c>{saltBase64}:{keyBase64}</c>（2 段，固定 100k 次迭代）。
    /// </summary>
    /// <param name="hash">存储的哈希字符串。</param>
    /// <param name="salt">解析出的盐。</param>
    /// <param name="key">解析出的派生密钥。</param>
    /// <param name="iterations">解析出的迭代次数。</param>
    /// <returns>解析成功返回 true。</returns>
    static bool TryParse(string hash, out byte[] salt, out byte[] key, out int iterations)
    {
        salt = [];
        key = [];
        iterations = 0;

        if (string.IsNullOrWhiteSpace(hash))
            return false;

        var parts = hash.Split(':');
        try
        {
            if (parts.Length == 2)
            {
                // 旧格式：salt:key，固定 100k 次迭代。
                salt = Convert.FromBase64String(parts[0]);
                key = Convert.FromBase64String(parts[1]);
                iterations = LegacyIterations;
                return true;
            }

            if (parts.Length == 4 &&
                string.Equals(parts[0], VersionPrefix, StringComparison.Ordinal) &&
                int.TryParse(parts[1], out var parsedIterations) &&
                parsedIterations is > 0 and <= MaxAcceptedIterations)
            {
                salt = Convert.FromBase64String(parts[2]);
                key = Convert.FromBase64String(parts[3]);
                iterations = parsedIterations;
                return true;
            }
        }
        catch (FormatException)
        {
            // Base64 非法：视为无效哈希，不抛异常（登录按密码错误处理）。
            salt = [];
            key = [];
            iterations = 0;
        }

        return false;
    }
}
