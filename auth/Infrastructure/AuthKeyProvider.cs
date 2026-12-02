using System.Security.Cryptography;
using Microsoft.IdentityModel.Tokens;

namespace MeowAuth.Infrastructure;

/// <summary>
/// RSA 签名密钥提供者（单例）：启动时从 <c>Jwt:PrivateKeyPath</c> 加载 PEM 私钥，
/// 可选地从 <c>Jwt:PublicKeyPath</c> 加载公钥；对外暴露 RS256 的
/// <see cref="SigningCredentials"/>、公钥 <see cref="RsaSecurityKey"/> 与 JWKS 所需的公钥参数。
///
/// <para>
/// 私钥只存在于本进程内存中，不会写入日志或仓库；签名算法固定 RSA-SHA256（RS256），
/// 每个 JWT header 都带 <c>kid</c>，方便 api / 前端按 JWKS 本地验签。
/// </para>
/// </summary>
public sealed class AuthKeyProvider : IDisposable
{
    readonly RSA _privateKey;
    readonly RSA? _publicKey;
    readonly RSAParameters _publicParameters;

    /// <summary>
    /// 加载 RSA 密钥并构造签名凭据。配置缺失 / 文件不可读 / 密钥太小都会直接抛异常（启动即失败）。
    /// </summary>
    /// <param name="configuration">应用配置（读取 <c>Jwt</c> 段）。</param>
    /// <param name="logger">日志。</param>
    /// <exception cref="InvalidOperationException">没有配置私钥路径，或私钥不是合法的 RSA PEM。</exception>
    /// <exception cref="FileNotFoundException">配置的 PEM 文件不存在。</exception>
    public AuthKeyProvider(IConfiguration configuration, ILogger<AuthKeyProvider> logger)
    {
        var section = configuration.GetSection("Jwt");
        KeyId = section.GetValue<string>("KeyId") is { Length: > 0 } configuredKeyId
            ? configuredKeyId
            : "meow-auth-1";

        var privateKeyPath = section.GetValue<string>("PrivateKeyPath");
        if (string.IsNullOrWhiteSpace(privateKeyPath))
            throw new InvalidOperationException(
                "Jwt:PrivateKeyPath is not configured；认证服务必须配置 RSA 私钥（PKCS#8 PEM）");

        var resolvedPrivateKeyPath = ResolvePath(privateKeyPath);
        if (!File.Exists(resolvedPrivateKeyPath))
            throw new FileNotFoundException($"Jwt:PrivateKeyPath 指向的文件不存在：{resolvedPrivateKeyPath}");

        _privateKey = RSA.Create();
        try
        {
            _privateKey.ImportFromPem(File.ReadAllText(resolvedPrivateKeyPath));
        }
        catch (Exception ex)
        {
            _privateKey.Dispose();
            throw new InvalidOperationException(
                $"Jwt:PrivateKeyPath 不是合法的 RSA 私钥 PEM：{resolvedPrivateKeyPath}", ex);
        }

        if (_privateKey.KeySize < 2048)
        {
            _privateKey.Dispose();
            throw new InvalidOperationException(
                $"Jwt:PrivateKeyPath 的 RSA 密钥只有 {_privateKey.KeySize} 位，至少需要 2048 位");
        }

        // 公钥文件用于 JWKS / 本地验签；未单独配置时退化为从私钥导出公钥部分。
        var publicKeyPath = section.GetValue<string>("PublicKeyPath");
        if (!string.IsNullOrWhiteSpace(publicKeyPath))
        {
            var resolvedPublicKeyPath = ResolvePath(publicKeyPath);
            if (!File.Exists(resolvedPublicKeyPath))
                throw new FileNotFoundException($"Jwt:PublicKeyPath 指向的文件不存在：{resolvedPublicKeyPath}");

            _publicKey = RSA.Create();
            try
            {
                _publicKey.ImportFromPem(File.ReadAllText(resolvedPublicKeyPath));
            }
            catch (Exception ex)
            {
                _publicKey.Dispose();
                _privateKey.Dispose();
                throw new InvalidOperationException(
                    $"Jwt:PublicKeyPath 不是合法的 RSA 公钥 PEM：{resolvedPublicKeyPath}", ex);
            }
        }

        // 公钥参数只导出一次，避免每次请求都碰 RSA 实例（线程安全 + 快）。
        _publicParameters = (_publicKey ?? _privateKey).ExportParameters(includePrivateParameters: false);

        SigningKey = new RsaSecurityKey(_privateKey) { KeyId = KeyId };
        SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.RsaSha256);
        PublicSecurityKey = new RsaSecurityKey(_publicKey ?? _privateKey) { KeyId = KeyId };

        logger.LogInformation(
            "[AuthKey] RSA 签名密钥已加载 kid={KeyId} keySize={KeySize} publicKeyPath={HasPublicKey}",
            KeyId,
            _privateKey.KeySize,
            _publicKey != null);
    }

    /// <summary>JWT header 里的密钥标识（<c>kid</c>），默认 <c>meow-auth-1</c>。</summary>
    public string KeyId { get; }

    /// <summary>RS256 签名凭据（access / refresh token 共用同一把密钥）。</summary>
    public SigningCredentials SigningCredentials { get; }

    /// <summary>RS256 签名用的 <see cref="RsaSecurityKey"/>（带 <c>kid</c>）。</summary>
    public RsaSecurityKey SigningKey { get; }

    /// <summary>公钥安全密钥（带 <c>kid</c>），供本地验签方复用。</summary>
    public RsaSecurityKey PublicSecurityKey { get; }

    /// <summary>JWKS 需要的公钥参数（模数 / 指数），只含公开部分。</summary>
    public RSAParameters PublicParameters => _publicParameters;

    /// <summary>释放 RSA 实例（随进程生命周期存在，进程退出时由容器调用）。</summary>
    public void Dispose()
    {
        _privateKey.Dispose();
        _publicKey?.Dispose();
    }

    /// <summary>相对路径按应用输出目录解析；绝对路径原样返回。</summary>
    /// <param name="path">配置的密钥路径。</param>
    /// <returns>绝对路径。</returns>
    static string ResolvePath(string path)
        => Path.IsPathRooted(path) ? path : Path.Combine(AppContext.BaseDirectory, path);
}
