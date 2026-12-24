using Microsoft.AspNetCore.WebUtilities;
using System.Text;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

// Relative paths start at the API project folder.
var configuredPath = app.Configuration["Storage:Path"]
    ?? throw new InvalidOperationException("Storage:Path is required.");
var storagePath = Path.GetFullPath(configuredPath, app.Environment.ContentRootPath);

try
{
    Directory.CreateDirectory(storagePath);
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
{
    // Keep the API running so the dashboard can report the problem.
    app.Logger.LogWarning(ex, "Could not create the storage directory.");
}

app.MapGet("/api/health", () =>
{
    if (!IsStorageAvailable(storagePath))
    {
        return Results.Json(new { server = "online", storage = "unavailable" },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    return Results.Ok(new { server = "online", storage = "available" });
}).WithName("GetHealth");

app.MapGet("/api/files", () =>
{
    try
    {
        var files = VisibleFiles(storagePath)
            .OrderBy(file => file.Name, StringComparer.Ordinal)
            .Select(FileMetadata)
            .ToList();

        return Results.Ok(files);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return Results.Problem("Unable to list stored files.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}).WithName("ListFiles");

app.MapGet("/api/files/{id}", (string id) =>
{
    try
    {
        // Match a listed ID without treating client input as a filesystem path.
        var file = VisibleFiles(storagePath).FirstOrDefault(f => FileId(f.Name) == id);

        // ASP.NET Core streams the bytes and disposes the stream after the response.
        return Results.File(file.OpenRead(), "application/octet-stream", file.Name,
            enableRangeProcessing: true);
    }
    catch (Exception ex) when (ex is NullReferenceException or FileNotFoundException)
    {
        return Results.Problem("File not found.", statusCode: 404);
    }

    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return Results.Problem("Unable to read stored file.", statusCode: 503);
    }
}).WithName("DownloadFile");

var reserveBytes = app.Configuration.GetValue<long>("Storage:ReserveBytes", 0);
if (reserveBytes < 0)
    throw new InvalidOperationException("Storage:ReserveBytes cannot be negative.");

long UsableBytes(long availableBytes) => Math.Max(0L, availableBytes - reserveBytes);

app.MapGet("/api/storage", (HttpResponse response) =>
{
    // Report the whole volume containing Storage, not just the uploaded files.
    response.Headers.CacheControl = "no-store";
    try
    {
        if (!Directory.Exists(storagePath))
            return Results.Problem("Storage directory unavailable.", statusCode: 503);

        var drive = new DriveInfo(storagePath);
        var totalBytes = drive.TotalSize;
        if (totalBytes <= 0)
            return Results.Problem("Storage capacity unavailable.", statusCode: 503);

        // Disk quotas can make less space available to the API than is free overall.
        var usedBytes = totalBytes - drive.TotalFreeSpace;
        var availableBytes = drive.AvailableFreeSpace;

        return Results.Ok(new
        {
            totalBytes,
            usedBytes,
            availableBytes,
            reservedBytes = reserveBytes,
            usableBytes = UsableBytes(availableBytes),
            usagePercentage = Math.Round(100.0 * usedBytes / totalBytes, 2)
        });
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return Results.Problem("Storage capacity unavailable.", statusCode: 503);
    }
}).WithName("GetStorage");

app.MapGet("/api/storage/drives", async (HttpResponse response, CancellationToken cancellation) =>
{
    response.Headers.CacheControl = "no-store";
    try
    {
        return Results.Ok(await StorageDrives.ListAsync(storagePath, cancellation));
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return Results.Problem("Unable to list storage drives.", statusCode: 503);
    }
}).WithName("ListStorageDrives");

// Keep concurrent requests from spending the same free space.
var diskWriter = new SemaphoreSlim(1, 1);

app.MapPost("/api/files", async (HttpRequest request, CancellationToken cancellation) =>
{
    if (request.ContentType?.Split(';')[0].Trim().Equals("multipart/form-data",
        StringComparison.OrdinalIgnoreCase) != true)
        return Results.Problem("Use multipart/form-data.", statusCode: 415);

    // Reject cross-site browser form submissions to this local API.
    if (request.Headers["Sec-Fetch-Site"] == "cross-site")
        return Results.Problem("Cross-site uploads are disabled.", statusCode: 403);

    var limit = request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
    if (limit is { IsReadOnly: false })
        limit.MaxRequestBodySize = null; // Only this route streams against disk capacity.

    var boundary = Microsoft.Net.Http.Headers.HeaderUtilities.RemoveQuotes(
        request.GetTypedHeaders().ContentType?.Boundary ?? default).Value;
    if (string.IsNullOrWhiteSpace(boundary) || boundary.Length > 128)
        return Results.Problem("Invalid multipart boundary.", statusCode: 400);

    string? temporaryPath = null;
    try
    {
        // Check headers before reading the body or creating a temporary file.
        // Content-Length includes multipart framing. Allow room for that overhead
        // and use the streaming checks for borderline or unknown sizes.
        const long multipartAllowance = 64 * 1024;
        var drive = new DriveInfo(storagePath);
        var usableBytes = UsableBytes(drive.AvailableFreeSpace);
        if (request.ContentLength is long length && length - multipartAllowance > usableBytes)
            return Results.Problem("Insufficient storage for upload.", statusCode: 507);

        // Clients that know the exact file size can also send it for chunked requests.
        long? declaredSize = null;
        if (request.Headers.TryGetValue("X-File-Size", out var sizeHeader))
        {
            if (!long.TryParse(sizeHeader.ToString(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var bytes))
                return Results.Problem("X-File-Size must be a non-negative byte count.", statusCode: 400);

            if (bytes > usableBytes)
                return Results.Problem("Insufficient storage for upload.", statusCode: 507);

            declaredSize = bytes;
        }

        // Avoid ReadFormAsync buffering the entire file on the system drive.
        var reader = new MultipartReader(boundary, request.Body);
        var section = await reader.ReadNextSectionAsync(cancellation);
        var file = section?.AsFileSection();
        if (file == null || file.Name != "file")
            return Results.Problem("Send one file in the 'file' field.", statusCode: 400);

        var name = file.FileName;
        if (!IsValidFileName(name))
            return Results.Problem("Use a valid filename without a directory path.", statusCode: 400);

        // Keep partial files out of GET /api/files until the copy completes.
        var destination = Path.Combine(storagePath, name);
        if (File.Exists(destination) || Directory.Exists(destination))
            return Results.Problem("That name is already in use.", statusCode: 409);

        var staging = Path.Combine(storagePath, $".upload-{Guid.NewGuid():N}");
        await using (var output = new FileStream(staging, FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 1, useAsync: true))
        {
            temporaryPath = staging;
            var buffer = new byte[128 * 1024];
            int count;
            while ((count = await section!.Body.ReadAsync(buffer, cancellation)) > 0)
            {
                if (declaredSize.HasValue && count > declaredSize.Value - output.Position)
                    return Results.Problem("File size differs from X-File-Size.", statusCode: 400);

                await diskWriter.WaitAsync(cancellation);
                try
                {
                    if (UsableBytes(drive.AvailableFreeSpace) < count)
                        return Results.Problem("Insufficient storage for upload.", statusCode: 507);

                    await output.WriteAsync(buffer.AsMemory(0, count), cancellation);
                }
                finally
                {
                    diskWriter.Release();
                }
            }

            if (declaredSize.HasValue && output.Position != declaredSize.Value)
                return Results.Problem("File size differs from X-File-Size.", statusCode: 400);
        }

        if (await reader.ReadNextSectionAsync(cancellation) != null)
            return Results.Problem("Send exactly one file and no extra fields.", statusCode: 400);

        cancellation.ThrowIfCancellationRequested();
        try
        {
            File.Move(staging, destination, overwrite: false);
            temporaryPath = null;
        }
        catch (IOException) when (File.Exists(destination) || Directory.Exists(destination))
        {
            return Results.Problem("That name is already in use.", statusCode: 409);
        }

        return Results.Json(FileMetadata(new FileInfo(destination)), statusCode: 201);
    }
    catch (BadHttpRequestException ex)
    {
        return Results.Problem("Invalid upload request.", statusCode: ex.StatusCode);
    }
    catch (InvalidDataException)
    {
        return Results.Problem("Invalid multipart form.", statusCode: 400);
    }
    catch (IOException ex) when (OperatingSystem.IsWindows()
        ? (ex.HResult & 0xffff) is 39 or 112 : ex.HResult == 28)
    {
        // Other processes can consume space between the check and the write.
        return Results.Problem("Insufficient storage for upload.", statusCode: 507);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return Results.Problem("Unable to save the file.", statusCode: 503);
    }
    finally
    {
        if (temporaryPath != null)
        {
            try { File.Delete(temporaryPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                app.Logger.LogWarning(ex, "Could not remove incomplete upload.");
            }
        }
    }
}).WithName("UploadFile");

app.Run();

static IEnumerable<FileInfo> VisibleFiles(string directory) =>
    new DirectoryInfo(directory).EnumerateFiles()
        .Where(file => !file.Name.StartsWith('.') &&
            (file.Attributes & (FileAttributes.Hidden | FileAttributes.ReparsePoint)) == 0);

static string FileId(string name) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(name));

static object FileMetadata(FileInfo file) => new
{
    id = FileId(file.Name),
    name = file.Name,
    size = file.Length,
    lastModifiedUtc = file.LastWriteTimeUtc
};

static bool IsValidFileName(string name)
{
    // Keep names portable between macOS and Windows.
    if (string.IsNullOrWhiteSpace(name) || name != name.Trim() ||
        name.StartsWith('.') || name.EndsWith('.') || Encoding.UTF8.GetByteCount(name) > 255 ||
        name.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c)))
        return false;

    return !System.Text.RegularExpressions.Regex.IsMatch(name.Split('.')[0].TrimEnd(),
        @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase |
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);
}

static bool IsStorageAvailable(string directory)
{
    try
    {
        // Check listing and writing without touching any uploaded files.
        using var entries = Directory.EnumerateFileSystemEntries(directory).GetEnumerator();
        entries.MoveNext();

        var probePath = Path.Combine(directory, $".health-{Guid.NewGuid():N}");
        using var probe = new FileStream(probePath, FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 4096, FileOptions.DeleteOnClose);
        probe.WriteByte(1);
        probe.Flush();
        return true;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return false;
    }
}
