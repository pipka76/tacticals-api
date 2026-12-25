using System.Security.Cryptography;
using System.Text;
using tacticals_api_server.Domain.Bots;
using tacticals_bot_server;

// Plays the bots of any number of battles. Game servers call it (see BotProtocol); it calls nobody.
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<BotSessions>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<BotSessions>());

var app = builder.Build();

var secret = app.Configuration["BotServer:Secret"];
if (string.IsNullOrEmpty(secret))
    throw new InvalidOperationException("BotServer:Secret is not set. Give it the API's BotServer:Secret, e.g. in the environment as BotServer__Secret.");
var expected = SHA256.HashData(Encoding.UTF8.GetBytes($"Bearer {secret}"));

app.MapGet("/health", (BotSessions sessions) => new { Protocol = BotProtocol.Version, Sessions = sessions.Count });

var bots = app.MapGroup("/");
bots.AddEndpointFilter(async (context, next) =>
{
    var given = SHA256.HashData(Encoding.UTF8.GetBytes(context.HttpContext.Request.Headers.Authorization.ToString()));
    if (CryptographicOperations.FixedTimeEquals(given, expected))
        return await next(context);
    app.Logger.LogWarning("{Path} from {Address} refused: wrong or no secret", context.HttpContext.Request.Path, context.HttpContext.Connection.RemoteIpAddress);
    return Results.Unauthorized();
});

bots.MapPost(BotProtocol.StartPath, (BotStartRequest request, BotSessions sessions) =>
{
    if (request.Version != BotProtocol.Version)
        return Refuse(request, $"protocol {request.Version}, this server speaks {BotProtocol.Version}");
    var map = request.Map;
    long cells = (long)map.Width * map.Height;
    if (map.Width <= 0 || map.Height <= 0 || map.CellSize <= 0 || cells > 1_000_000
        || map.Heights.Length != cells || map.Passable.Length != cells || map.Forest.Length != cells)
        return Refuse(request, "the map's size and its cells don't match");

    return Results.Ok(new BotStartReply { Army = sessions.Start(request) });
});

// 404 has the game server start the session again.
bots.MapPost(BotProtocol.TurnPath, (BotTurnRequest request, BotSessions sessions) =>
    sessions.Turn(request) is { } orders ? Results.Ok(new BotTurnReply { Orders = orders }) : Results.NotFound());

bots.MapPost(BotProtocol.EndPath, (BotEndRequest request, BotSessions sessions) =>
{
    sessions.End(request.Session);
    return Results.Ok();
});

app.Run();
return;

IResult Refuse(BotStartRequest request, string reason)
{
    app.Logger.LogWarning("{Name} refused, session {Session}: {Reason}", request.Name, request.Session, reason);
    return Results.BadRequest(reason);
}
