namespace QP11.WebApi.Services;

/// <summary>
/// 微信机器人默认配置值。
/// 客户机 appsettings.json 由安装程序保留旧文件时可能缺少 WechatBot 节或 ReplyTemplate 键，
/// 桌面端配置页与配置下发接口统一用此默认模板兜底，避免回复模板为空。
/// </summary>
public static class WechatBotDefaults
{
    public const string ReplyTemplate =
        "车架号: {vin}\n{brand} {series}\n车型: {models}\n年款: {yearRange}\n发动机: {engine}\n排量: {displacement}\n驱动: {driveMode}\n变速箱: {gearboxType}\n请核实车架号与实车是否一致，适配数据仅供参考，如有差异请及时反馈";
}
