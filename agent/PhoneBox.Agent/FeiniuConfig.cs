using System.Text.Json.Serialization;

namespace PhoneBox.Agent;

/// <summary>
/// 飞牛 fnOS 服务器的监控与远程关机设置（默认关闭）。
/// 复用本机“关闭飞牛”工具已经配置好的 SSH 私钥和关机脚本，不保存服务器密码；路径请在 config.json 中填写。
/// 下发给手机的只有显示名称和采集结果，不包含地址、用户、密钥路径或脚本路径。
/// </summary>
public sealed class FeiniuConfig
{
    public string? Name { get; set; } = "飞牛服务器";
    /// <summary>只有 JSON 里明确写成 true 才启用，误写的字符串或数字不会打开它。</summary>
    [JsonConverter(typeof(OptInBoolJsonConverter))]
    public bool Enabled { get; set; }
    /// <summary>飞牛 NAS 的局域网 IP 或主机名。</summary>
    public string? Host { get; set; }
    public int Port { get; set; } = 22;
    public string? User { get; set; } = "root";
    /// <summary>指定私钥完整路径；留空时按“关闭飞牛”的规则在 KeyDir 下查找 fnos_&lt;机器指纹&gt;_ed25519。</summary>
    public string? KeyFile { get; set; }
    /// <summary>“关闭飞牛”工具保存密钥的目录，密钥文件名由当前电脑的机器指纹决定；请在 config.json 的 feiniu.keyDir 中填写。</summary>
    public string? KeyDir { get; set; }
    /// <summary>“关闭飞牛”工具的关机脚本；远程关机按钮直接调用它，请在 config.json 的 feiniu.shutdownScript 中填写。</summary>
    public string? ShutdownScript { get; set; }
    /// <summary>采集间隔（秒）。</summary>
    public int PollSeconds { get; set; } = 4;

    internal static FeiniuConfig Normalized(FeiniuConfig? c)
    {
        c ??= new();
        var host = string.IsNullOrWhiteSpace(c.Host) ? null : c.Host.Trim();
        if (host is { Length: > 255 }) host = host[..255];
        var user = string.IsNullOrWhiteSpace(c.User) ? "root" : c.User.Trim();
        if (user.Length > 64) user = user[..64];
        var keyDir = string.IsNullOrWhiteSpace(c.KeyDir) ? null : c.KeyDir.Trim();
        var keyFile = string.IsNullOrWhiteSpace(c.KeyFile) ? null : c.KeyFile.Trim();
        var script = string.IsNullOrWhiteSpace(c.ShutdownScript) ? null : c.ShutdownScript.Trim();
        var name = string.IsNullOrWhiteSpace(c.Name) ? "飞牛服务器" : c.Name.Trim();
        if (name.Length > 40) name = name[..40];
        return new FeiniuConfig
        {
            Name = name,
            Enabled = c.Enabled,
            Host = host,
            Port = c.Port is > 0 and <= 65535 ? c.Port : 22,
            User = user,
            KeyFile = keyFile,
            KeyDir = keyDir,
            ShutdownScript = script,
            PollSeconds = Math.Clamp(c.PollSeconds <= 0 ? 4 : c.PollSeconds, 2, 60),
        };
    }
}
