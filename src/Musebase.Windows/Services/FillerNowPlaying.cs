using System.IO;
using System.Text;
using System.Text.Json;

namespace Musebase.Windows.Services;

/// <summary>
/// 광고 중 재생되는 필러 MP3의 곡 정보를 읽는다. 필러는 별도 앱 Mutefy가 재생하며
/// <c>%LOCALAPPDATA%\Mutefy\filler-now.json</c>에 현재 곡을 적는다(Mutefy의 FillerNowPlayingFile).
/// SMTC에는 필러가 잡히지 않으므로 이 파일이 유일한 출처다.
/// </summary>
public static class FillerNowPlaying
{
    /// <summary>이 시간보다 오래된 파일은 "재생 중 아님"으로 본다 — Mutefy가 5초마다 갱신한다.</summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(15);

    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Mutefy", "filler-now.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <param name="StartedAtUtc">필러 곡이 시작된 시각. 재생 위치는 여기서 계산한다.</param>
    /// <param name="CoverPath">태그에서 꺼낸 앨범 커버 파일. 없으면 null.</param>
    public sealed record Track(
        string Title,
        string Artist,
        string Album,
        TimeSpan? Duration,
        DateTimeOffset StartedAtUtc,
        string? CoverPath);

    private sealed record Payload(
        string? Title,
        string? Artist,
        string? Album,
        double? DurationSeconds,
        string? StartedAtUtc,
        string? UpdatedAtUtc,
        string? CoverPath);

    /// <summary>필러 곡이 지금 재생 중이면 그 곡, 아니면 null.</summary>
    public static Track? TryRead()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;

            var payload = JsonSerializer.Deserialize<Payload>(File.ReadAllText(FilePath), JsonOptions);
            if (payload is null || string.IsNullOrWhiteSpace(payload.Title)) return null;
            if (!DateTimeOffset.TryParse(payload.UpdatedAtUtc, out var updated)) return null;
            if (Math.Abs((DateTimeOffset.UtcNow - updated).TotalSeconds) > MaxAge.TotalSeconds) return null;
            if (!DateTimeOffset.TryParse(payload.StartedAtUtc, out var started)) return null;

            var duration = payload.DurationSeconds is > 0 ? TimeSpan.FromSeconds(payload.DurationSeconds.Value) : (TimeSpan?)null;
            var cover = !string.IsNullOrEmpty(payload.CoverPath) && File.Exists(payload.CoverPath) ? payload.CoverPath : null;

            // 파일명이 NFD(자소 분리)로 저장된 경우 한글이 쪼개져 보이므로 NFC로 맞춘다.
            return new Track(
                Compose(payload.Title),
                Compose(payload.Artist),
                Compose(payload.Album),
                duration,
                started,
                cover);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 쓰는 도중이거나 손상된 파일 — 필러 정보 없음으로 처리한다.
            return null;
        }
    }

    /// <summary>커버 파일을 읽는다. 읽지 못하면 null.</summary>
    public static byte[]? ReadCover(Track track)
    {
        if (track.CoverPath is null) return null;
        try
        {
            return File.ReadAllBytes(track.CoverPath);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static string Compose(string? text) => (text ?? string.Empty).Normalize(NormalizationForm.FormC);
}
