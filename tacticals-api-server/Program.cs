using Microsoft.EntityFrameworkCore;
using tacticals_api_server.Domain.Database;
using tacticals_api_server.Domain.GameServers;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
// Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddMvc();
builder.Services.AddDbContext<ApiDatabaseContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("Tacticals") ?? "Data Source=tacticals.db"));
builder.Services.Configure<GameServerOptions>(builder.Configuration.GetSection(GameServerOptions.Section));
builder.Services.Configure<BotServerOptions>(builder.Configuration.GetSection(BotServerOptions.Section));
builder.Services.AddSingleton<GameServerManager>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<GameServerManager>());

var app = builder.Build();

// Apply any pending migrations and create the database if it doesn't exist
using var scope = app.Services.CreateScope();
var dbContext = scope.ServiceProvider.GetRequiredService<ApiDatabaseContext>();
dbContext.Database.Migrate();

// Configure the HTTP request pipeline.
//if (app.Environment.IsDevelopment())
//{
    app.UseSwagger();
    app.UseSwaggerUI();
//}

//app.UseHttpsRedirection();
app.MapControllers();
app.Run();
