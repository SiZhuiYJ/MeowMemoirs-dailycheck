using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace api.Shared;

/// <summary>
/// JWT 校验参数的唯一构造入口。
/// 主 API、Redis 撤销中间件、未来的第二个后端都从这里取参数，
/// 避免各写一份 HS256/Issuer/Audience 配置（将来切换 RS256/JWKS 时也只改这里）。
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
    /// <exception cref="InvalidOperationException"><c>Jwt:Key</c> 未配置或 <c>Jwt:Issuer</c>/<c>Jwt:Audience</c> 为空。</exception>
    public static TokenValidationParameters BuildParameters(
        IConfiguration configuration,
        bool validateLifetime = true,
        TimeSpan? clockSkew = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection("Jwt");
        var key = section.GetValue<string>("Key") ?? string.Empty;
        var issuer = section.GetValue<string>("Issuer") ?? string.Empty;
        var audience = section.GetValue<string>("Audience") ?? string.Empty;

        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException("Jwt:Key is not configured");
        if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(audience))
            throw new InvalidOperationException("Jwt:Issuer / Jwt:Audience is not configured");

        return new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = validateLifetime,
            ValidateIssuerSigningKey = true,
            ValidIssuer = issuer,
            ValidAudience = audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)),
            ClockSkew = clockSkew ?? TimeSpan.FromMinutes(5)
        };
    }
}
