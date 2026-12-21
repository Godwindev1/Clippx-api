using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using System.Text.RegularExpressions;

static class Endpoints
{
    public static void MapClipxEndpoints(this WebApplication app)
    {
        app.MapGet("/", () => Results.Content(Html.Page, "text/html"));
        app.MapGet("/api/config", () => Results.Ok(new
        {
            youtube = Environment.GetEnvironmentVariable("ENABLE_YOUTUBE") == "true",
            maxUploadMb = int.TryParse(Environment.GetEnvironmentVariable("MAX_UPLOAD_MB"), out var mb) ? mb : 500
        }));
        app.MapPost("/api/uploads", async (HttpRequest request, CancellationToken ct) =>
        {
            var limitMb = int.TryParse(Environment.GetEnvironmentVariable("MAX_UPLOAD_MB"), out var mb) && mb > 0 ? mb : 500;
            if (!request.HasFormContentType) return Results.BadRequest(new { error = "Multipart form data required." });
            var form = await request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null) return Results.BadRequest(new { error = "No file provided." });
            if (file.Length > (long)limitMb * 1024 * 1024) return Results.BadRequest(new { error = $"Max upload size is {limitMb} MB." });

            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (ext is not ".mp4" and not ".mov" and not ".mkv" and not ".webm")
                return Results.BadRequest(new { error = "Accepted types: mp4, mov, mkv, webm." });

            var id = Guid.NewGuid().ToString("N")[..12];
            var dir = Path.Combine(Directory.GetCurrentDirectory(), "uploads");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, id + ext);
            await using (var output = File.Create(path))
            await using (var input = file.OpenReadStream())
                await input.CopyToAsync(output, ct);

            var probe = await Proc.Capture("ffprobe",
                new[] { "-v", "error", "-show_entries", "format=duration:stream=codec_type", "-of", "json", "--", path }, ct);
            if (probe.Code != 0)
            {
                File.Delete(path);
                return Results.BadRequest(new { error = "Invalid video file." });
            }
            using var doc = JsonDocument.Parse(probe.Stdout);
            if (!doc.RootElement.TryGetProperty("streams", out var streams) ||
                !streams.EnumerateArray().Any(stream => stream.GetProperty("codec_type").GetString() == "video"))
            {
                File.Delete(path);
                return Results.BadRequest(new { error = "File does not contain a video stream." });
            }
            if (!doc.RootElement.TryGetProperty("format", out var format) ||
                !double.TryParse(format.GetProperty("duration").GetString(), out var duration))
            {
                File.Delete(path);
                return Results.BadRequest(new { error = "Invalid video file." });
            }
            return Results.Ok(new { id, durationSeconds = duration });
        }).RequireRateLimiting("api");
        app.MapPost("/api/clips", async (ClipRequest req, Clipper c) =>
        {
            var err = c.Validate(req);
            return err is null
                ? Results.Ok(new { id = await c.Enqueue(req) })
                : Results.BadRequest(new { error = err });
        }).RequireRateLimiting("api");
        app.MapGet("/api/jobs/{id}", (string id) =>
            Clipper.Jobs.TryGetValue(id, out var job) ? Results.Ok(job) : Results.NotFound());
        app.MapPost("/api/suggest", async (SuggestRequest req, Clipper c, CancellationToken ct) =>
        {
            if (!string.IsNullOrWhiteSpace(req.SourceId))
            {
                if (!Regex.IsMatch(req.SourceId, "^[a-f0-9]{12}$")) return Results.BadRequest(new { error = "Invalid source id." });
                var file = Directory.EnumerateFiles(Clipper.UploadDir, req.SourceId + ".*").FirstOrDefault();
                if (file is null) return Results.NotFound();
                return Results.Ok(Array.Empty<Suggestion>());
            }
            if (!Clipper.IsYouTube(req.Url)) return Results.BadRequest(new { error = "Only YouTube URLs are allowed." });
            try { return Results.Ok(await c.SuggestAsync(req.Url ?? "", ct)); }
            catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        }).RequireRateLimiting("api");
        app.MapGet("/files/{id}", (string id) =>
        {
            if (!Regex.IsMatch(id, "^[a-f0-9]{12}$")) return Results.NotFound();
            var path = Path.Combine(Clipper.Dir, id + ".mp4");
            return File.Exists(path) ? Results.File(Path.GetFullPath(path), "video/mp4", enableRangeProcessing: true) : Results.NotFound();
        });
    }
}
