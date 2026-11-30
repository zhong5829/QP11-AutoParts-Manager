namespace QP11.WebApi.Services;

/// <summary>
/// 网络打印接口共享密钥（桌面客户端与 WebApi 同程序分发，密钥编译进程序集，无需用户配置）。
/// 仅用于 /api/printer/* 接口的轻量防误触校验，内网环境使用。
/// </summary>
public static class PrintApiAuth
{
    public const string HeaderName = "X-Print-Key";
    public const string Key = "QP11-NetPrint-9f3a7c2e-2026";
}
