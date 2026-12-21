class FileCleanupService : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var ttl = int.TryParse(Environment.GetEnvironmentVariable("FILE_TTL_MINUTES"), out var minutes) ? minutes : 60;
            foreach (var dirName in new[] { "uploads", "clips" })
            {
                var dir = Path.Combine(Directory.GetCurrentDirectory(), dirName);
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.GetFiles(dir))
                    if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddMinutes(-ttl))
                        try { File.Delete(file); } catch { }
            }
            await Task.Delay(TimeSpan.FromMinutes(5), ct);
        }
    }
}
