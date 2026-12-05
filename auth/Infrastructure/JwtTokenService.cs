using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Security.Claims;
using MeowAuth.Data;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace MeowAuth.Infrastructure;

/// <summary>
/// JWT 相关配置选项。
/// </summary>
public class JwtOptions
{
    /// <summary>
    /// 令牌签发者。
    /// </summary>
    public string Issuer { get; set; } = string.Empty;

    /// <summary>
    /// 令牌受众。
    /// </summary>
    public string Audience { get; set; } = string.Empty;

    /// <summary>
    /// 旧版 HS256 共享密钥：仅在未配置 RSA 公钥时作为验签兼容兜底，不用于本服务签发。
    /// </summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>
    /// RSA 私钥 PEM 路径（PKCS#8 / PKCS#1），用于 RS256 签发。
    /// </summary>
    public string PrivateKeyPath { get; set; } = string.Empty;

    /// <summary>
    /// RSA 公钥 PEM 路径，用于本地验签与 JWKS 发布；缺省时从私钥导出公钥部分。
    /// </summary>
    public string PublicKeyPath { get; set; } = string.Empty;

    /// <summary>
    /// JWT header 里的密钥标识（<c>kid</c>），默认 <c>meow-auth-1</c>。
    /// </summary>
    public string KeyId { get; set; } = "meow-auth-1";

    /// <summary>
    /// 对外公开的认证服务地址，用于构造 discovery 的 <c>jwks_uri</c>。
    /// </summary>
    public string PublicBaseUrl { get; set; } = "https://auth.meowmemoirs.cn";

    /// <summary>
    /// 访问令牌有效分钟数。
    /// </summary>
    public int AccessTokenMinutes { get; set; } = 30;

    /// <summary>
    /// 刷新令牌有效天数。
    /// </summary>
    public int RefreshTokenDays { get; set; } = 7;
}

/// <summary>
/// 访问令牌与刷新令牌的组合。
/// </summary>
public class TokenPair
{
    /// <summary>
    /// 访问令牌字符串。
    /// </summary>
    public string AccessToken { get; set; } = string.Empty;

    /// <summary>
    /// 刷新令牌字符串。
    /// </summary>
    public string RefreshToken { get; set; } = string.Empty;

    /// <summary>
    /// 访问令牌过期时间（UTC）。
    /// </summary>
    public DateTime AccessTokenExpiresAt { get; set; }

    /// <summary>
    /// 刷新令牌过期时间（UTC）。
    /// </summary>
    public DateTime RefreshTokenExpiresAt { get; set; }

    /// <summary>
    /// 本次签发使用的设备会话标识（JWT sid）。登录时新建、刷新/改资料时沿用，
    /// 用于把「登录记录」与当前请求会话对应起来。
    /// </summary>
    public string SessionId { get; set; } = string.Empty;
}

/// <summary>
/// JWT 令牌服务接口。
/// </summary>
public interface IJwtTokenService
{
    /// <summary>
    /// 为指定用户生成访问令牌和刷新令牌。
    /// </summary>
    /// <param name="user">用户实体。</param>
    /// <param name="sessionId">沿用已有设备会话标识；为空时新建。</param>
    /// <returns>访问令牌与刷新令牌组合。</returns>
    TokenPair GenerateTokens(User user, string? sessionId = null);

    /// <summary>
    /// 验证刷新令牌有效性并返回声明主体。
    /// </summary>
    /// <param name="refreshToken">刷新令牌字符串。</param>
    /// <returns>验证通过返回声明主体，否则返回 null。</returns>
    ClaimsPrincipal? ValidateRefreshToken(string refreshToken);
}

/// <summary>
/// 默认的 JWT 令牌服务实现：用 <see cref="AuthKeyProvider"/> 的 RSA 私钥以 RS256 签发双 token，
/// 用 RSA 公钥本地验签刷新令牌，不回调任何外部服务。
/// </summary>
/// <param name="options">JWT 配置选项。</param>
/// <param name="keyProvider">RSA 签名密钥提供者。</param>
public class JwtTokenService(IOptions<JwtOptions> options, AuthKeyProvider keyProvider) : IJwtTokenService
{
    readonly JwtOptions _options = options.Value;

    /// <summary>
    /// 为指定用户生成新的访问令牌和刷新令牌。
    /// </summary>
    /// <param name="user">用户实体。</param>
    /// <param name="sessionId">沿用已有设备会话标识；为空时新建。</param>
    /// <returns>访问令牌与刷新令牌组合。</returns>
    public TokenPair GenerateTokens(User user, string? sessionId = null)
    {
        var jti = Guid.NewGuid().ToString("N");
        // 设备会话标识 sid：登录时新建，刷新时沿用。
        // 登出只撤销这一个 sid，其它设备不受影响（按设备登出）。
        var sid = string.IsNullOrWhiteSpace(sessionId) ? Guid.NewGuid().ToString("N") : sessionId;

        var accessExpires = DateTime.UtcNow.AddMinutes(_options.AccessTokenMinutes);
        var refreshExpires = DateTime.UtcNow.AddDays(_options.RefreshTokenDays);

        var accessToken = CreateToken(user, jti, accessExpires, AuthConstants.AccessTokenType, sid);
        var refreshToken = CreateToken(user, jti, refreshExpires, AuthConstants.RefreshTokenType, sid);

        return new TokenPair
        {
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            AccessTokenExpiresAt = accessExpires,
            RefreshTokenExpiresAt = refreshExpires,
            SessionId = sid
        };
    }

    /// <summary>
    /// 验证刷新令牌是否有效（RS256 公钥本地验签 + Issuer/Audience/有效期 + typ=refresh）。
    /// </summary>
    /// <param name="refreshToken">刷新令牌字符串。</param>
    /// <returns>验证通过的声明主体，否则为 null。</returns>
    public ClaimsPrincipal? ValidateRefreshToken(string refreshToken)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
            return null;

        var parameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateIssuerSigningKey = true,
            ValidateLifetime = true,
            ValidIssuer = _options.Issuer,
            ValidAudience = _options.Audience,
            IssuerSigningKey = keyProvider.PublicSecurityKey,
            // 只接受 RS256：本服务签发的 refresh 令牌固定 RS256，防止算法混淆。
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            ClockSkew = TimeSpan.FromMinutes(1)
        };

        try
        {
            var handler = new JwtSecurityTokenHandler();
            var principal = handler.ValidateToken(refreshToken, parameters, out var validatedToken);

            if (validatedToken is not JwtSecurityToken jwt)
                return null;

            var type = jwt.Claims.FirstOrDefault(c => c.Type == AuthConstants.TokenTypeClaim)?.Value;
            if (!string.Equals(type, AuthConstants.RefreshTokenType, StringComparison.OrdinalIgnoreCase))
                return null;

            return principal;
        }
        catch (SecurityTokenException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// 创建包含基本声明和类型信息的 RS256 JWT，header 固定带 <c>kid</c>。
    /// </summary>
    /// <param name="user">用户实体。</param>
    /// <param name="jti">令牌唯一标识。</param>
    /// <param name="expires">过期时间。</param>
    /// <param name="tokenType">令牌类型：access 或 refresh。</param>
    /// <param name="sid">设备会话标识。</param>
    /// <returns>序列化后的 JWT 字符串。</returns>
    string CreateToken(User user, string jti, DateTime expires, string tokenType, string sid)
    {
        var issuedAt = DateTime.UtcNow;
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(JwtRegisteredClaimNames.Email, user.Email ?? string.Empty),
            new(ClaimTypes.Role, user.Role),
            new(JwtRegisteredClaimNames.Jti, jti),
            new(AuthConstants.TokenTypeClaim, tokenType),
            new(AuthConstants.SessionIdClaim, sid)
        };

        // 必须显式写入 iat（签发时间）：
        // 服务端「登出即时生效」依赖「撤销时间戳 vs 令牌签发时间」来判断，
        // 而 JwtSecurityToken 的默认构造不会带上 iat，导致旧令牌无法被判定为已撤销。
        var payload = new JwtPayload(
            _options.Issuer,
            _options.Audience,
            claims,
            notBefore: null,
            expires: expires,
            issuedAt: issuedAt);

        var header = new JwtHeader(keyProvider.SigningCredentials);
        // 保证 header 一定带 kid（JwtHeader 会从 SigningCredentials 的 Key.KeyId 自动填，
        // 这里显式再写一次，避免某些 IdentityModel 版本/自定义凭据下丢失）。
        header[AuthConstants.KeyIdHeaderName] = keyProvider.KeyId;

        var token = new JwtSecurityToken(header, payload);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
