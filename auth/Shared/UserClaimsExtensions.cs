using System.Security.Claims;
using System.Text;

namespace MeowAuth.Shared;

/// <summary>
/// 从 <see cref="ClaimsPrincipal"/> 读取当前登录用户 ID 的唯一实现。
/// 历史上 10 个 Controller 各有一份 private GetUserId()，逻辑还不一致；
/// 新代码与未来后端统一使用这里的扩展方法。
/// </summary>
public static class UserClaimsExtensions
{
    /// <summary>
    /// 读取当前令牌的用户 ID（<c>ulong</c>）。
    /// </summary>
    /// <param name="principal">当前请求的用户主体（Controller 里的 <c>User</c>）。</param>
    /// <returns>解析出的用户 ID。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="principal"/> 为 null。</exception>
    /// <exception cref="InvalidOperationException">令牌里没有用户 ID，或 ID 不是合法的 ulong。</exception>
    public static ulong GetUserId(this ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);

        foreach (var claimType in AuthConstants.UserIdClaimTypes)
        {
            var value = principal.FindFirstValue(claimType);
            if (string.IsNullOrEmpty(value))
                continue;

            if (ulong.TryParse(value, out var userId))
                return userId;

            throw new InvalidOperationException(
                $"无法解析用户ID：claim '{claimType}' 的值为 '{value}'，不是有效的 ulong。");
        }

        var claimsDump = string.Join(", ", principal.Claims.Select(c => $"{c.Type}:{c.Value}"));
        throw new InvalidOperationException($"在令牌中未找到用户ID。现有 claims: {claimsDump}");
    }
}
