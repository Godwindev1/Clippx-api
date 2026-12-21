using System.Text;
using System.Text.Json;
using System.Collections.Concurrent;
using System.Threading.Channels;
using System.Diagnostics;
using System.Text.RegularExpressions;
class Clipper(IHttpClientFactory http) : BackgroundService
{
    public static readonly string Dir = Path.Combine(Directory.GetCurrentDirectory(), "clips");
    const int MaxSeconds = 300;

    public ConcurrentDictionary<string, Job> Jobs { get; } = new();
    readonly Channel<string> queue = Channel.CreateUnbounded<string>();

    public static bool IsYouTube(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" &&
        u.Host is "youtube.com" or "www.youtube.com" or "m.youtube.com" or "youtu.be";

    public static bool TryTime(string? s, out double seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(s)) return false;
        double total = 0;
        foreach (var part in s.Trim().Split(':'))
        {
            if (!double.TryParse(part, out var v) || v < 0) return false;
            total = total * 60 + v;
        }
        seconds = total;
        return true;
    }

    static string Fmt(double sec) => TimeSpan.FromSeconds(Math.Round(sec)).ToString(@"hh\:mm\:ss");
    static string Tail(string s) => s.Length > 400 ? s[^400..] : s;

    public string? Validate(ClipRequest r)
    {
        if (!IsYouTube(r.Url)) return "Only YouTube URLs are allowed.";
        if (!TryTime(r.Start, out var s) || !TryTime(r.End, out var e)) return "Use times like 9:36 or 1:02:03.";
        if (e <= s) return "End must be after start.";
        if (e - s > MaxSeconds) return $"Max clip length is {MaxSeconds} seconds.";
        return null;
    }

    public string Enqueue(ClipRequest r)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        Jobs[id] = new Job { Id = id, Request = r };
        queue.Writer.TryWrite(id);
        return id;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Dir);
        await foreach (var id in queue.Reader.ReadAllAsync(ct))
        {
            var job = Jobs[id];
            try { await RunAsync(job, ct); }
            catch (Exception ex) { job.Status = "error"; job.Error = ex.Message; }
        }
    }

    async Task RunAsync(Job job, CancellationToken ct)
    {
        job.Status = "running";
        TryTime(job.Request.Start, out var s);
        TryTime(job.Request.End, out var e);

        var args = new List<string>
        {
            "--cookies-from-browser",
            "--no-playlist",
            "--download-sections", $"*{Fmt(s)}-{Fmt(e)}",
            "--force-keyframes-at-cuts",
            "-f", "bv*[height<=720]+ba/b[height<=720]",
            "--merge-output-format", "mp4",
            "-o", Path.Combine(Dir, job.Id + ".%(ext)s"),
            "--", job.Request.Url
        };
        var (code, err) = await Proc.Run("yt-dlp", args, ct);
        var output = Path.Combine(Dir, job.Id + ".mp4");
        if (code != 0 || !File.Exists(output)) throw new Exception("yt-dlp failed: " + Tail(err));

        if (job.Request.Vertical)
        {
            var tmp = Path.Combine(Dir, job.Id + ".v.mp4");
            var (c2, err2) = await Proc.Run("ffmpeg", new[]
            {
                "-y", "-i", output, "-vf", "crop=ih*9/16:ih,scale=1080:1920", "-c:a", "copy", tmp
            }, ct);
            if (c2 != 0) throw new Exception("ffmpeg failed: " + Tail(err2));
            File.Move(tmp, output, true);
        }
        job.Status = "done";
    }

    // ---- AI suggestions: captions -> LLM -> validated clip ranges

    public async Task<List<Suggestion>> SuggestAsync(string url, CancellationToken ct)
    {
        var key = Environment.GetEnvironmentVariable("OPENROUTER_API_KEY");
        if (string.IsNullOrWhiteSpace(key)) throw new Exception("Set OPENROUTER_API_KEY to use AI suggestions.");

        var transcript = await GetTranscriptAsync(url, ct);
        if (transcript.Length > 60000) transcript = transcript[..60000];

        var body = JsonSerializer.Serialize(new
        {
            model = Environment.GetEnvironmentVariable("LLM_MODEL") ?? "openai/gpt-4o-mini",
            response_format = new { type = "json_object" },
            messages = new object[]
            {
                new { role = "system", content =
                    "You pick the best short clips from a video transcript. Each line is '[seconds] text'. " +
                    "Return JSON only: {\"clips\":[{\"start\":<seconds>,\"end\":<seconds>,\"title\":\"...\",\"reason\":\"...\"}]}. " +
                    "Give 3 to 5 clips, 20 to 60 seconds each, starting and ending on complete thoughts, with a strong hook." },
                new { role = "user", content = transcript }
            }
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://openrouter.ai/api/v1/chat/completions")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new("Bearer", key);

        var res = await http.CreateClient().SendAsync(req, ct);
        var json = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new Exception("LLM error: " + Tail(json));

        using var doc = JsonDocument.Parse(json);
        var content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
        var i = content.IndexOf('{'); var k = content.LastIndexOf('}');
        if (i < 0 || k < i) throw new Exception("LLM returned no JSON.");

        using var parsed = JsonDocument.Parse(content[i..(k + 1)]);
        var list = new List<Suggestion>();
        foreach (var c in parsed.RootElement.GetProperty("clips").EnumerateArray())
        {
            var s = c.GetProperty("start").GetDouble();
            var e = c.GetProperty("end").GetDouble();
            if (s < 0 || e <= s || e - s > MaxSeconds) continue; // never trust model timestamps blindly
            list.Add(new Suggestion(Fmt(s), Fmt(e),
                c.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "",
                c.TryGetProperty("reason", out var r) ? r.GetString() ?? "" : ""));
        }
        return list;
    }

    async Task<string> GetTranscriptAsync(string url, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        var tmp = Path.Combine(Dir, "tmp");
        Directory.CreateDirectory(tmp);
        var (_, err) = await Proc.Run("yt-dlp", new[]
        {
            "--skip-download", "--write-auto-subs", "--write-subs", "--sub-langs", "en.*",
            "--sub-format", "vtt", "--no-playlist", "-o", Path.Combine(tmp, id), "--", url
        }, ct);

        var file = Directory.GetFiles(tmp, id + "*.vtt").FirstOrDefault();
        try
        {
            if (file is null) throw new Exception("No English captions found. " + Tail(err));
            return ParseVtt(File.ReadAllText(file));
        }
        finally { foreach (var f in Directory.GetFiles(tmp, id + "*")) File.Delete(f); }
    }

    static string ParseVtt(string vtt)
    {
        var sb = new StringBuilder();
        double t = 0;
        var last = "";
        foreach (var raw in vtt.Split('\n'))
        {
            var line = raw.Trim();
            var m = Regex.Match(line, @"^(\d+):(\d+):(\d+)\.\d+\s+-->");
            if (m.Success)
            {
                t = int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60 + int.Parse(m.Groups[3].Value);
                continue;
            }
            if (line.Length == 0 || line.StartsWith("WEBVTT") || line.StartsWith("Kind:") ||
                line.StartsWith("Language:") || line.StartsWith("NOTE")) continue;
            var text = Regex.Replace(line, "<[^>]+>", "").Trim();
            if (text.Length == 0 || text == last) continue; // auto-captions repeat lines
            last = text;
            sb.AppendLine($"[{(int)t}] {text}");
        }
        return sb.ToString();
    }
}

static class Proc
{
    public static async Task<(int Code, string Stderr)> Run(string Executable, IEnumerable<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(Executable) {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true // Prevents a console window from flashing
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new Exception("Could not start " + Executable);
        var err = p.StandardError.ReadToEndAsync(ct);
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMinutes(10));
        try { await p.WaitForExitAsync(cts.Token); }
        catch { try { p.Kill(true); } catch { } throw; }
        await stdout;
        return (p.ExitCode, await err);
    }
}