using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Saturn.Bot.Service.Extensions;
using Saturn.Bot.Service.Infrastructure;
using Saturn.Telegram.Db;
using Saturn.Telegram.Db.Extensions;
using Saturn.Telegram.Lib.Extensions;

var builder = Host.CreateApplicationBuilder();

builder.Logging.AddJsonConsoleLogging();
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.None);
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.None);
builder.Services
    .AddTelegramBotClient<Program>()
    .AddServices(builder.Configuration);

builder.Logging.AddTelegramLogger(opts =>
{
    var loggingChatId = builder.Configuration.GetSectionOrThrow("LOG_CHAT_ID").ParseLong();
    opts.TelegramLoggingChatId = loggingChatId;
    opts.MinimumLevel = LogLevel.Error;
    opts.AddFilter(AtlasCloudCostLogger.Category, LogLevel.Information);
});

builder.Services.AddSaturnContext(builder.Configuration);

var app = builder.Build();

app.ApplyMigrations<SaturnContext>();
app.Run();
