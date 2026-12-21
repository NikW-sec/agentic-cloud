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
        var files = new DirectoryInfo(storagePath).EnumerateFiles()
            .Where(file => !file.Name.StartsWith('.') &&
                (file.Attributes & (FileAttributes.Hidden | FileAttributes.ReparsePoint)) == 0)
            .OrderBy(file => file.Name, StringComparer.Ordinal)
            .Select(file => new
            {
                // Use a URL-safe filename ID until we store upload metadata.
                id = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(file.Name)),
                name = file.Name,
                size = file.Length,
                lastModifiedUtc = file.LastWriteTimeUtc
            })
            .ToList();

        return Results.Ok(files);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return Results.Problem("Unable to list stored files.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}).WithName("ListFiles");

app.Run();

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
