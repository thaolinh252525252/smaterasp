using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.StaticFiles;
using System.Text.Json;
using System.Text.Json.Serialization;

[ApiController]
[Route("api/[controller]")]
public class VideosController : ControllerBase
{
    private readonly IWebHostEnvironment _env;
    private readonly IConfiguration _cfg;

    private static readonly JsonSerializerOptions JsonOpt = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public VideosController(IWebHostEnvironment env, IConfiguration cfg)
    {
        _env = env;
        _cfg = cfg;
    }

    // ---------- Helpers ----------
private string Root()
{
    var conf = _cfg["VideosRoot"];
    if (!string.IsNullOrWhiteSpace(conf))
    {
        Directory.CreateDirectory(conf); // ✅ đảm bảo tồn tại
        return conf;
    }

    // fallback cho dev/local
    var fallback = Path.Combine(_env.ContentRootPath, "App_Data", "videos");
    Directory.CreateDirectory(fallback);
    return fallback;
}


// ===== DIAGNOSTICS: XOÁ SAU KHI OK =====

[HttpGet("_diag/where")]
public IActionResult DiagWhere()
{
    var root = Root();
    return Ok(new
    {
        EnvContentRoot = _env.ContentRootPath,
        EnvWebRoot = _env.WebRootPath,
        VideosRoot = root,
        Exists = Directory.Exists(root)
    });
}

[HttpGet("_diag/list")]
public IActionResult DiagList()
{
    var root = Root();
    if (!Directory.Exists(root)) return Ok(new { root, error = "root-not-exist" });

    var files = Directory.EnumerateFiles(root)
        .Where(p => !p.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        .Select(p => new
        {
            name = Path.GetFileName(p),
            bytes = new FileInfo(p).Length
        })
        .ToList();

    return Ok(new { root, count = files.Count, files });
}

[HttpGet("_diag/check/{*name}")]
public IActionResult DiagCheck(string name)
{
    var root = Root();
    var fileName = Path.GetFileName(name);
    var full = Path.Combine(root, fileName);
    var ok = System.IO.File.Exists(full);

    return Ok(new
    {
        queryName = name,
        fileName,
        root,
        full,
        exists = ok
    });
}


    private string MetaPath(string fileName) => Path.Combine(Root(), fileName + ".json");

    public class UploadMeta
    {
        public string? App { get; set; }
        public string? Note { get; set; }
        public string? Ts { get; set; }              // ISO-8601 từ client
        public int? DurationSeconds { get; set; }
    }

    public class VideoRow : UploadMeta
    {
        public string Name { get; set; } = default!;
        public long Bytes { get; set; }
        public DateTime LastWriteUtc { get; set; }
        public string Url { get; set; } = default!;
    }

    // ---------- 1) Upload ----------
    [HttpPost("upload")]
    [RequestSizeLimit(1024L * 1024L * 300)] // 300 MB
    public async Task<IActionResult> Upload(
        [FromHeader(Name = "x-api-key")] string apiKey,
        IFormFile file,
        [FromForm] string? app,
        [FromForm] string? note,
        [FromForm] string? ts,
        [FromForm(Name = "durationSeconds")] int? durationSeconds)
    {
        if (apiKey != _cfg["ApiKey"]) return Unauthorized(new { error = "invalid api key" });
        if (file == null || file.Length == 0) return BadRequest(new { error = "file missing" });

        var safeName = Path.GetFileName(file.FileName);
        var id = $"{DateTime.UtcNow:yyyyMMdd_HHmmssfff}_{safeName}";
        var full = Path.Combine(Root(), id);

        await using (var fs = System.IO.File.Create(full))
            await file.CopyToAsync(fs);

        var meta = new UploadMeta { App = app, Note = note, Ts = ts, DurationSeconds = durationSeconds };
        await System.IO.File.WriteAllTextAsync(MetaPath(id), JsonSerializer.Serialize(meta, JsonOpt));

        return Ok(new { id, app, note, ts, durationSeconds });
    }

    // ---------- 2) List: { total, items } ----------
    [HttpGet]
    public IActionResult List([FromQuery] DateTime? from, [FromQuery] DateTime? to,
                              [FromQuery] string? app, [FromQuery] int skip = 0,
                              [FromQuery] int take = 100, [FromQuery] string? q = null)
    {
        var root = Root();
        var rows = Directory.EnumerateFiles(root)
            .Where(p => !p.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            .Select(p =>
            {
                var fi = new FileInfo(p);
                var name = fi.Name;

                UploadMeta? m = null;
                var mp = MetaPath(name);
                if (System.IO.File.Exists(mp))
                {
                    try { m = JsonSerializer.Deserialize<UploadMeta>(System.IO.File.ReadAllText(mp)); } catch { }
                }

                var link = Url.ActionLink(nameof(GetOne), values: new { name }) 
                           ?? $"{Request.Scheme}://{Request.Host}/api/videos/{name}";

                return new VideoRow
                {
                    Name = name,
                    Bytes = fi.Length,
                    LastWriteUtc = fi.LastWriteTimeUtc,
                    App = m?.App,
                    Note = m?.Note,
                    Ts = m?.Ts,
                    DurationSeconds = m?.DurationSeconds,
                    Url = link
                };
            });

        if (from.HasValue) rows = rows.Where(r => r.LastWriteUtc >= from.Value.ToUniversalTime());
        if (to.HasValue)   rows = rows.Where(r => r.LastWriteUtc <= to.Value.ToUniversalTime());
        if (!string.IsNullOrWhiteSpace(app))
            rows = rows.Where(r => string.Equals(r.App, app, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(q))
            rows = rows.Where(r => (r.Note ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
                                 || r.Name.Contains(q, StringComparison.OrdinalIgnoreCase));

        var total = rows.Count();
        var page = rows.OrderByDescending(r => r.LastWriteUtc)
                       .Skip(Math.Max(0, skip))
                       .Take(Math.Clamp(take, 1, 500))
                       .ToList();

        return Ok(new { total, items = page });
    }

    // ---------- 3) Stream/Download (catch-all) ----------
    [HttpGet("{*name}")]
    public IActionResult GetOne([FromRoute] string name, [FromQuery] bool download = false)
    {
        var root = Root();
        var fileName = Path.GetFileName(name); // chống traversal
        var full = Path.Combine(root, fileName);

        Console.WriteLine($"[Videos] ContentRoot={_env.ContentRootPath}");
        Console.WriteLine($"[Videos] Root={root}");
        Console.WriteLine($"[Videos] Query name={name} -> fileName={fileName}");
        Console.WriteLine($"[Videos] FullPath={full} Exists={System.IO.File.Exists(full)}");

        if (!System.IO.File.Exists(full)) return NotFound();

        var provider = new FileExtensionContentTypeProvider();
        if (!provider.TryGetContentType(full, out var contentType))
            contentType = full.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? "video/mp4" : "application/octet-stream";

        Response.Headers["Accept-Ranges"] = "bytes";

        return download
            ? PhysicalFile(full, contentType, fileDownloadName: fileName, enableRangeProcessing: true)
            : PhysicalFile(full, contentType, enableRangeProcessing: true);
    }

    // ---------- 3b) HEAD (giúp player probe nhanh) ----------
    [HttpHead("{*name}")]
    public IActionResult HeadOne([FromRoute] string name) => GetOne(name, download: false);

    // ---------- 4) Delete ----------
    [HttpDelete("{*name}")]
    public IActionResult DeleteOne([FromRoute] string name, [FromQuery] string key)
    {
        if (key != (_cfg["ParentKey"] ?? _cfg["CleanupKey"] ?? "")) return Unauthorized(new { error = "invalid key" });

        var full = Path.Combine(Root(), Path.GetFileName(name));
        if (!System.IO.File.Exists(full)) return NotFound();

        System.IO.File.Delete(full);
        var mp = MetaPath(Path.GetFileName(name));
        if (System.IO.File.Exists(mp)) System.IO.File.Delete(mp);

        return Ok(new { deleted = Path.GetFileName(name) });
    }

    // ---------- 5) Cleanup ----------
    [HttpGet("cleanup")]
    public IActionResult Cleanup([FromQuery] string key, [FromQuery] bool dryRun = false, [FromQuery] bool wipeAll = false)
    {
        if (key != (_cfg["CleanupKey"] ?? "")) return Unauthorized(new { error = "invalid cleanup key" });

        int days = int.TryParse(_cfg["RetentionDays"], out var d) ? d : 7;
        var thresholdUtc = DateTime.UtcNow.AddDays(-days);

        var root = Root();
        var scanned = 0;
        var deleted = new List<string>();

        foreach (var f in Directory.EnumerateFiles(root).Where(p => !p.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
        {
            scanned++;
            var fi = new FileInfo(f);

            bool shouldDelete;
            if (wipeAll)
            {
                shouldDelete = true;
            }
            else
            {
                var metaPath = f + ".json";
                DateTime pivotUtc;
                if (System.IO.File.Exists(metaPath))
                {
                    try
                    {
                        var meta = JsonSerializer.Deserialize<UploadMeta>(System.IO.File.ReadAllText(metaPath));
                        if (!string.IsNullOrWhiteSpace(meta?.Ts)
                            && DateTime.TryParse(meta.Ts, null,
                                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                                out var tsUtc))
                            pivotUtc = tsUtc;
                        else
                            pivotUtc = fi.LastWriteTimeUtc;
                    }
                    catch { pivotUtc = fi.LastWriteTimeUtc; }
                }
                else pivotUtc = fi.LastWriteTimeUtc;

                shouldDelete = pivotUtc < thresholdUtc;
            }

            if (shouldDelete)
            {
                if (!dryRun) System.IO.File.Delete(f);
                deleted.Add(fi.Name);
                var mp = f + ".json";
                if (System.IO.File.Exists(mp) && !dryRun) System.IO.File.Delete(mp);
            }
        }

        return Ok(new { days, thresholdUtc, scanned, deletedCount = deleted.Count, deleted, dryRun, wipeAll });
    }
}
