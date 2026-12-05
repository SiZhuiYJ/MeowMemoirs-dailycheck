using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace MeowAuth.Shared;

/// <summary>
/// JWT 校验参数的唯一构造入口。
/// 独立认证服务与 api、Redis 撤销中间件共用同一份 Issuer/Audience/密钥配置约定。
///
/// <para>
/// 默认使用 RS256：优先从 <c>Jwt:PublicKeyPath</c> 读取 RSA 公钥 PEM（本地验签，无网络请求）。
/// 未配置公钥时回退到旧版 HS256 <c>Jwt:Key</c>，仅用于过渡/本地调试。
/// </para>
/// </summary>
public static class MeowJwt
{
    /// <summary>
    /// 根据 <c>Jwt</c> 配置段构造 JWT 校验参数。
    /// </summary>
    /// <param name="configuration">应用配置。</param>
    /// <param name="validateLifetime">是否校验过期时间。Redis 撤销中间件自行判定过期，传 false。</param>
    /// <param name="clockSkew">允许的时钟偏移；不传时使用 IdentityModel 默认的 5 分钟。</param>
    /// <returns>可复用的 <see cref="TokenValidationParameters"/>。</returns>
    /// <exception cref="InvalidOperationException">
    /// <c>Jwt:Issuer</c>/<c>Jwt:Audience</c> 为空，或既没有 <c>Jwt:PublicKeyPath</c> 也没有 <c>Jwt:Key</c>。
    /// </exception>
    public static TokenValidationParameters BuildParameters(
        IConfiguration configuration,
        bool validateLifetime = true,
        TimeSpan? clockSkew = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection("Jwt");
        var issuer = section.GetValue<string>("Issuer") ?? string.Empty;
        var audience = section.GetValue<string>("Audience") ?? string.Empty;
        var keyId = section.GetValue<string>("KeyId");

        if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(audience))
            throw new InvalidOperationException("Jwt:Issuer / Jwt:Audience is not configured");

        var publicKeyPath = section.GetValue<string>("PublicKeyPath");
        var parameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = validateLifetime,
            ValidateIssuerSigningKey = true,
            ValidIssuer = issuer,
            ValidAudience = audience,
            ClockSkew = clockSkew ?? TimeSpan.FromMinutes(5)
        };

        if (!string.IsNullOrWhiteSpace(publicKeyPath))
        {
            // RSA 公钥只加载一次（TokenValidationParameters 由调用方缓存复用）。
            var rsa = RSA.Create();
            rsa.ImportFromPem(File.ReadAllText(ResolvePath(publicKeyPath)));
            parameters.IssuerSigningKey = new RsaSecurityKey(rsa) { KeyId = keyId };

            // 显式限定只接受 RS256：避免未来引入多 key / JWKS 时被「算法混淆」类攻击
            // （例如用对称密钥冒充 RSA 公钥验签）绕过校验。
            parameters.ValidAlgorithms = [SecurityAlgorithms.RsaSha256];
            return parameters;
        }

        // —— 过渡兼容：旧 HS256 共享密钥 ——
        var key = section.GetValue<string>("Key") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException(
                "Jwt:PublicKeyPath (RS256) 或 Jwt:Key (HS256) 至少配置一个");

        parameters.IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key));
        return parameters;
    }

    /// <summary>公钥路径是相对路径时，按应用输出目录解析（与 appsettings 中其他资源路径一致）。</summary>
    /// <param name="path">配置里的密钥路径。</param>
    /// <returns>绝对路径。</returns>
    static string ResolvePath(string path)
        => Path.IsPathRooted(path) ? path : Path.Combine(AppContext.BaseDirectory, path);
}
