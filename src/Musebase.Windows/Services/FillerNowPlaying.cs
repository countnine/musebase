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

    public sealed record Track(string Title, string Artist);

    private sealed record Payload(string? Title, string? Artist, string? UpdatedAtUtc);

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

            // 파일명이 NFD(자소 분리)로 저장된 경우 한글이 쪼개져 보이므로 NFC로 맞춘다.
            return new Track(
                payload.Title.Normalize(NormalizationForm.FormC),
                (payload.Artist ?? string.Empty).Normalize(NormalizationForm.FormC));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 쓰는 도중이거나 손상된 파일 — 필러 정보 없음으로 처리한다.
            return null;
        }
    }
}
