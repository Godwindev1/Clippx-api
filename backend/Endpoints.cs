using System.Text.RegularExpressions;

static class Endpoints
{
    public static void MapClipxEndpoints(this WebApplication app)
    {
        app.MapGet("/", () => Results.Content(Html.Page, "text/html"));
        app.MapPost("/api/clips", async (ClipRequest req, Clipper c) =>
        {
            var err = c.Validate(req);
            return err is null
                ? Results.Ok(new { id = await c.Enqueue(req) })
                : Results.BadRequest(new { error = err });
        });
        app.MapGet("/api/jobs/{id}", (string id) =>
            Clipper.Jobs.TryGetValue(id, out var job) ? Results.Ok(job) : Results.NotFound());
        app.MapPost("/api/suggest", async (SuggestRequest req, Clipper c, CancellationToken ct) =>
        {
            if (!Clipper.IsYouTube(req.Url)) return Results.BadRequest(new { error = "Only YouTube URLs are allowed." });
            try { return Results.Ok(await c.SuggestAsync(req.Url, ct)); }
            catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        });
        app.MapGet("/files/{id}", (string id) =>
        {
            if (!Regex.IsMatch(id, "^[a-f0-9]{12}$")) return Results.NotFound();
            var path = Path.Combine(Clipper.Dir, id + ".mp4");
            return File.Exists(path) ? Results.File(Path.GetFullPath(path), "video/mp4", enableRangeProcessing: true) : Results.NotFound();
        });
    }
}
