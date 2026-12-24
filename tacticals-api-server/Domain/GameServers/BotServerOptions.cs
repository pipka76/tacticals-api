namespace tacticals_api_server.Domain.GameServers;

/// <summary>
/// "BotServer" section of appsettings: where game servers reach the Bot server and the secret they
/// share with it. Without both, battles can't have bots. Keep the real secret out of the files, in
/// the environment: BotServer__Secret.
/// </summary>
public class BotServerOptions
{
    public const string Section = "BotServer";

    /// <summary>Base URL as the game server processes see it.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>The same as the Bot server's own BotServer:Secret.</summary>
    public string Secret { get; set; } = string.Empty;

    public bool IsConfigured => !string.IsNullOrEmpty(Url) && !string.IsNullOrEmpty(Secret);
}
