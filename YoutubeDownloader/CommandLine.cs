using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PowerKit.Extensions;
using YoutubeDownloader.Core.Downloading;
using YoutubeDownloader.Core.Resolving;
using YoutubeDownloader.Core.Tagging;
using YoutubeDownloader.Services;
using YoutubeExplode.Exceptions;
using YoutubeExplode.Playlists;
using YoutubeExplode.Videos;
using YoutubeExplode.Videos.Streams;

namespace YoutubeDownloader;

// Lets the app be driven from a terminal or a script, using the same settings as the user interface
public partial class CommandLine
{
    private const string HelpText = """
        Usage:
          YoutubeDownloader search [--album] <text>...
          YoutubeDownloader download [options] <link or text>...

        Every link or text is a separate item, so several albums can be downloaded at once.
        Links can point to a video, playlist, album, or channel.
        Text downloads the first search result.

        Options:
          --album          Treat text as the name of an album or playlist instead of a video
          --format <name>  mp3 (default), ogg, mp4, or webm
          --output <path>  Target folder (default: the folder from the app settings, or Downloads)
          --dry-run        List what would be downloaded, without downloading it
          --help           Show this text

        Playlists and albums are saved in their own subfolder. Files that already exist are skipped.
        """;

    private static readonly string[] Formats = ["mp3", "ogg", "mp4", "webm"];

    private readonly SettingsService _settings = new();

    private string Command { get; init; } = "help";

    private List<string> Queries { get; } = [];

    private bool IsAlbum { get; set; }

    private bool IsDryRun { get; set; }

    private string Format { get; set; } = "mp3";

    private string? OutputDirPath { get; set; }

    private string? Error { get; set; }

    // YouTube Music albums are playlists with this ID prefix
    private static bool IsAlbumId(PlaylistId id) =>
        id.Value.StartsWith("OLAK5uy_", StringComparison.Ordinal);

    private static bool IsLink(string query) =>
        Uri.TryCreate(query, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    private static string AddSuffix(string filePath, string suffix)
    {
        var extension = Path.GetExtension(filePath);
        return filePath[..^extension.Length] + suffix + extension;
    }

    private async Task SearchAsync(QueryResolver resolver, CancellationToken cancellationToken)
    {
        foreach (var query in Queries)
        {
            Console.WriteLine($"# {query}");

            if (IsAlbum)
            {
                foreach (var item in await resolver.SearchPlaylistsAsync(query, cancellationToken))
                {
                    var kind = IsAlbumId(item.Id) ? "album" : "playlist";
                    Console.WriteLine(
                        $"{item.Url}\t{kind}\t{item.Title}\t{item.Author?.ChannelTitle}"
                    );
                }
            }
            else
            {
                var result = await resolver.ResolveAsync('?' + query, cancellationToken);
                foreach (var video in result.Videos)
                {
                    Console.WriteLine(
                        $"{video.Url}\t{video.Duration}\t{video.Title}\t{video.Author.ChannelTitle}"
                    );
                }
            }
        }
    }

    private async Task<IReadOnlyList<Item>> ResolveItemsAsync(
        QueryResolver resolver,
        string query,
        string outputDirPath,
        CancellationToken cancellationToken
    )
    {
        var link = query;
        var isAlbum = IsAlbum;

        if (!IsLink(query))
        {
            if (!IsAlbum)
            {
                var search = await resolver.ResolveAsync('?' + query, cancellationToken);
                return search
                    .Videos.Take(1)
                    .Select(v => new Item(v, outputDirPath, null))
                    .ToArray();
            }

            // Prefer actual albums over playlists made by other users
            var playlists = await resolver.SearchPlaylistsAsync(query, cancellationToken);
            var playlist = playlists.FirstOrDefault(p => IsAlbumId(p.Id))
                ?? playlists.FirstOrDefault();

            if (playlist is null)
                return [];

            link = playlist.Url;
        }
        else if (PlaylistId.TryParse(query) is { } playlistId)
        {
            isAlbum |= IsAlbumId(playlistId);
        }

        var result = await resolver.ResolveAsync(link, cancellationToken);
        if (result.Kind is not (QueryResultKind.Playlist or QueryResultKind.Channel))
            return result.Videos.Select(v => new Item(v, outputDirPath, null)).ToArray();

        // Titles look like "Playlist: Album - Invincible"
        var title = result.Title[(result.Title.IndexOf(": ", StringComparison.Ordinal) + 2)..];
        if (title.StartsWith("Album - ", StringComparison.OrdinalIgnoreCase))
            title = title["Album - ".Length..];

        var dirName = Path.EscapeFileName(title).Trim(' ', '.');
        var dirPath = Path.Combine(
            outputDirPath,
            !string.IsNullOrWhiteSpace(dirName) ? dirName : "Playlist"
        );

        Console.WriteLine($"# {title} ({result.Videos.Count} items) {link}");

        return result
            .Videos.Select(
                (v, i) =>
                    new Item(
                        v,
                        dirPath,
                        isAlbum ? new AlbumTrack(title, i + 1, result.Videos.Count) : null
                    )
            )
            .ToArray();
    }

    private async Task DownloadItemAsync(
        VideoDownloader downloader,
        Item item,
        string filePath,
        CancellationToken cancellationToken
    )
    {
        // Playlists only provide partial metadata
        var video =
            item.Video as Video ?? await downloader.GetVideoAsync(item.Video.Id, cancellationToken);

        var option = await downloader.GetBestDownloadOptionAsync(
            video.Id,
            new VideoDownloadPreference(
                new Container(Format),
                _settings.LastVideoQualityPreference
            ),
            _settings.ShouldInjectLanguageSpecificAudioStreams,
            cancellationToken
        );

        // Use a temporary name, so that an interrupted download isn't skipped the next time
        var tempFilePath = AddSuffix(filePath, ".partial");

        try
        {
            await downloader.DownloadVideoAsync(
                tempFilePath,
                video,
                option,
                _settings.ShouldInjectSubtitles,
                _settings.FFmpegFilePath,
                cancellationToken: cancellationToken
            );

            if (_settings.ShouldInjectTags)
            {
                try
                {
                    await new MediaTagInjector().InjectTagsAsync(
                        tempFilePath,
                        video,
                        item.AlbumTrack,
                        cancellationToken
                    );
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Media tagging is not critical
                    Console.Error.WriteLine($"No tags: {video.Title}: {ex.Message}");
                }
            }

            File.Move(tempFilePath, filePath);
        }
        finally
        {
            File.Delete(tempFilePath);
        }
    }

    private async Task<bool> DownloadAsync(
        QueryResolver resolver,
        CancellationToken cancellationToken
    )
    {
        if (!IsDryRun && _settings.FFmpegFilePath is null && FFmpeg.TryGetCliFilePath() is null)
        {
            Console.Error.WriteLine("FFmpeg was not found. Install it or set its path in the app.");
            return false;
        }

        var outputDirPath = Path.GetFullPath(
            OutputDirPath
                ?? _settings.DefaultDownloadDirPath
                ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "Downloads"
                )
        );

        var failedCount = 0;
        var items = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);

        foreach (var query in Queries)
        {
            try
            {
                var queryItems = await ResolveItemsAsync(
                    resolver,
                    query,
                    outputDirPath,
                    cancellationToken
                );

                if (!queryItems.Any())
                    throw new InvalidOperationException("Nothing found.");

                foreach (var (i, item) in queryItems.Index())
                {
                    var fileName = FileNameTemplate.Apply(
                        _settings.FileNameTemplate,
                        item.Video,
                        new Container(Format),
                        item.DirPath != outputDirPath
                            ? (i + 1).ToString().PadLeft(queryItems.Count.ToString().Length, '0')
                            : null
                    );

                    var filePath = Path.Combine(item.DirPath, fileName);

                    // Different videos can have the same title
                    if (
                        items.TryGetValue(filePath, out var other)
                        && other.Video.Id != item.Video.Id
                    )
                        filePath = AddSuffix(filePath, $" [{item.Video.Id}]");

                    items.TryAdd(filePath, item);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failedCount++;
                Console.Error.WriteLine($"Failed: {query}: {ex.Message}");
            }
        }

        var downloadedCount = 0;
        var skippedCount = 0;

        using var downloader = new VideoDownloader(_settings.LastAuthCookies);

        await Parallel.ForEachAsync(
            items,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(_settings.ParallelLimit, 1, 10),
                CancellationToken = cancellationToken,
            },
            async (entry, innerCancellationToken) =>
            {
                var (filePath, item) = entry;

                if (File.Exists(filePath))
                {
                    Interlocked.Increment(ref skippedCount);
                    Console.WriteLine($"Exists: {filePath}");
                    return;
                }

                if (IsDryRun)
                {
                    Console.WriteLine($"Would download: {item.Video.Url}\t{filePath}");
                    return;
                }

                try
                {
                    await DownloadItemAsync(downloader, item, filePath, innerCancellationToken);
                    Interlocked.Increment(ref downloadedCount);
                    Console.WriteLine($"Done: {filePath}");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Interlocked.Increment(ref failedCount);
                    Console.Error.WriteLine(
                        $"Failed: {item.Video.Title} ({item.Video.Url}): {ex.Message}"
                    );
                }
            }
        );

        if (!IsDryRun)
        {
            Console.WriteLine(
                $"{downloadedCount} downloaded, {skippedCount} already existed, {failedCount} failed"
            );
        }

        return failedCount == 0;
    }

    public async Task<int> RunAsync()
    {
        if (Error is not null)
        {
            Console.Error.WriteLine(Error);
            Console.Error.WriteLine(HelpText);
            return 2;
        }

        if (Command == "help")
        {
            Console.WriteLine(HelpText);
            return 0;
        }

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, args) =>
        {
            args.Cancel = true;
            cancellation.Cancel();
        };

        try
        {
            _settings.Load();
            using var resolver = new QueryResolver(_settings.LastAuthCookies);

            if (Command == "search")
            {
                await SearchAsync(resolver, cancellation.Token);
                return 0;
            }

            return await DownloadAsync(resolver, cancellation.Token) ? 0 : 1;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Console.Error.WriteLine("Canceled");
            return 130;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed: {ex.Message}");
            return 1;
        }
    }

    private record Item(IVideo Video, string DirPath, AlbumTrack? AlbumTrack);
}

public partial class CommandLine
{
    // Returns null if the arguments are not a command, in which case the user interface should start
    public static CommandLine? TryParse(IReadOnlyList<string> args)
    {
        if (args.FirstOrDefault() is "--help" or "-h" or "help")
            return new CommandLine();

        if (args.FirstOrDefault() is not ("search" or "download"))
            return null;

        var commandLine = new CommandLine { Command = args[0] };

        for (var i = 1; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--help" or "-h":
                    return new CommandLine();
                case "--album":
                    commandLine.IsAlbum = true;
                    break;
                case "--dry-run":
                    commandLine.IsDryRun = true;
                    break;
                case "--format" when i + 1 < args.Count:
                    commandLine.Format = args[++i].ToLowerInvariant();
                    break;
                case "--output" when i + 1 < args.Count:
                    commandLine.OutputDirPath = args[++i];
                    break;
                case var option when option.StartsWith("--", StringComparison.Ordinal):
                    commandLine.Error = $"Unknown or incomplete option: {option}";
                    return commandLine;
                case var query when !string.IsNullOrWhiteSpace(query):
                    commandLine.Queries.Add(query.Trim());
                    break;
            }
        }

        if (!Formats.Contains(commandLine.Format))
            commandLine.Error = $"Unknown format: {commandLine.Format}";
        else if (commandLine.Queries.Count == 0)
            commandLine.Error = "Nothing to look up.";

        return commandLine;
    }
}
