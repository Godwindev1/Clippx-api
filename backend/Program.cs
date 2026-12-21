using FastJobs;
using FastJobs.Dashboard;
using FastJobs.Persistence;
using Testcontainers.PostgreSql;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options =>
{
    var mb = int.TryParse(builder.Configuration["MAX_UPLOAD_MB"], out var parsed) && parsed > 0 ? parsed : 500;
    options.Limits.MaxRequestBodySize = (long)mb * 1024 * 1024;
});
builder.Services.AddHttpClient();
builder.Services.AddSingleton<Clipper>();
builder.Services.AddFastJobsDashboard();

var connectionString = builder.Configuration["DB_CONNECTION_STRING"];
PostgreSqlContainer? container = null;
if (string.IsNullOrWhiteSpace(connectionString))
{
    container = new PostgreSqlBuilder("postgres:16")
        .WithDatabase("clipx")
        .WithUsername("postgres")
        .WithPassword("clipx_password")
        .Build();
    await container.StartAsync();
    connectionString = container.GetConnectionString();
}

builder.Services.AddFastJobs(
    options => options.WorkerCount = 2,
    new FastJobPostgresDependencies(options =>
    {
        options.ConnectionString = connectionString;
        options.SchemaName = "clipx_fastjobs";
    }));

var app = builder.Build();
app.Services.UseFastJobs();
app.UseFastJobsDashboard("/fastjobs");
app.UseStaticFiles();
app.UseRouting();
app.UseAntiforgery();
app.MapFastJobsDashboard();
app.MapClipxEndpoints();

if (container is not null)
{
    app.Lifetime.ApplicationStopping.Register(() =>
        container.DisposeAsync().AsTask().GetAwaiter().GetResult());
}

app.Run();
