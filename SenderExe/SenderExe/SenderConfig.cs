namespace SenderExe;

/// <summary>sender v2 全局配置：默认接收目录与协议版本。</summary>
internal static class SenderConfig
{
    /// <summary>默认接收目录：用户下载目录下的 Sender 文件夹，可按部署环境修改。</summary>
    public static readonly string DefaultSaveDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Sender");
    public const string AppName = "sender";
    public const string ProtocolVersion = "2.0";
}
