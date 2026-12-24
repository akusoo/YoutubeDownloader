using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PowerKit.Extensions;
using YoutubeDownloader.Core.Utils;
using YoutubeDownloader.Core.Utils.Extensions;
using YoutubeExplode.Videos;

namespace YoutubeDownloader.Core.Tagging;

public class MediaTagInjector
{
    private readonly MusicBrainzClient _musicBrainz = new();

    private void InjectMiscMetadata(MediaFile mediaFile, IVideo video)
    {
        var description = (video as Video)?.Description;
        if (!string.IsNullOrWhiteSpace(description))
            mediaFile.SetDescription(description);

        mediaFile.SetComment(
            $"""
            Downloaded using YoutubeDownloader (https://github.com/Tyrrrz/YoutubeDownloader)
            Video: {video.Title}
            Video URL: {video.Url}
            Channel: {video.Author.ChannelTitle}
            Channel URL: {video.Author.ChannelUrl}
            """
        );
    }

    // Used when MusicBrainz has no match, so that files still get an artist and title
    private void InjectFallbackMetadata(MediaFile mediaFile, IVideo video)
    {
        // Auto-generated music channels are named "<Artist> - Topic"
        var artist = video.Author.ChannelTitle.Trim();
        if (artist.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase))
            artist = artist[..^" - Topic".Length].TrimEnd();

        var title = video.Title.Trim();
        var artistPrefix = $"{artist} - ";
        if (
            artist.Length > 0
            && title.StartsWith(artistPrefix, StringComparison.OrdinalIgnoreCase)
            && title.Length > artistPrefix.Length
        )
        {
            title = title[artistPrefix.Length..].TrimStart();
        }

        if (artist.Length > 0)
            mediaFile.SetArtist(artist);

        if (title.Length > 0)
            mediaFile.SetTitle(title);

        if ((video as Video)?.UploadDate is { Year: > 1 } uploadDate)
            mediaFile.SetYear((uint)uploadDate.Year);
    }

    private async Task InjectMusicMetadataAsync(
        MediaFile mediaFile,
        IVideo video,
        CancellationToken cancellationToken = default
    )
    {
        var recordings = await _musicBrainz.SearchRecordingsAsync(video.Title, cancellationToken);

        var recording = recordings.FirstOrDefault(r =>
            // Recording title must be a part of the video title.
            // Recording artist must be a part of the video title or channel title.
            video.Title.Contains(r.Title, StringComparison.OrdinalIgnoreCase)
            && (
                video.Title.Contains(r.Artist, StringComparison.OrdinalIgnoreCase)
                || video.Author.ChannelTitle.Contains(r.Artist, StringComparison.OrdinalIgnoreCase)
            )
        );

        if (recording is null)
        {
            InjectFallbackMetadata(mediaFile, video);
            return;
        }

        mediaFile.SetArtist(recording.Artist);
        mediaFile.SetTitle(recording.Title);

        if (!string.IsNullOrWhiteSpace(recording.ArtistSort))
            mediaFile.SetArtistSort(recording.ArtistSort);

        if (!string.IsNullOrWhiteSpace(recording.Album))
            mediaFile.SetAlbum(recording.Album);
    }

    private async Task InjectThumbnailAsync(
        MediaFile mediaFile,
        IVideo video,
        CancellationToken cancellationToken = default
    )
    {
        var thumbnailUrl = video
            .Thumbnails.Where(t =>
                string.Equals(t.TryGetImageFormat(), "jpg", StringComparison.OrdinalIgnoreCase)
            )
            .OrderByDescending(t => t.Resolution.Area)
            .Select(t => t.Url)
            .FirstOrDefault()
            ?? $"https://i.ytimg.com/vi/{video.Id}/hqdefault.jpg";

        mediaFile.SetThumbnail(
            await Http.Client.GetByteArrayAsync(thumbnailUrl, cancellationToken)
        );
    }

    public async Task InjectTagsAsync(
        string filePath,
        IVideo video,
        AlbumTrack? albumTrack = null,
        CancellationToken cancellationToken = default
    )
    {
        using var mediaFile = MediaFile.Open(filePath);

        InjectMiscMetadata(mediaFile, video);
        await InjectMusicMetadataAsync(mediaFile, video, cancellationToken);
        await InjectThumbnailAsync(mediaFile, video, cancellationToken);

        // The album is known for certain here, so it takes precedence over the MusicBrainz match
        if (albumTrack is not null)
        {
            mediaFile.SetAlbum(albumTrack.Album);
            mediaFile.SetTrack((uint)albumTrack.Number, (uint)albumTrack.Count);
        }

        mediaFile.Save();
    }
}
