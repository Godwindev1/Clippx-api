var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHttpClient();
builder.Services.AddSingleton<Clipper>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Clipper>());

var app = builder.Build();
app.MapClipxEndpoints();
app.Run();
