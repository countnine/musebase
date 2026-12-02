using System.Windows.Threading;
using Musebase.Engine;

namespace Musebase.Windows.Services;

/// <summary>
/// 코디네이터에 넘기는 재생 소스. 광고 중 필러 MP3가 재생되면 그 곡을 "현재 곡"으로 내놓아
/// 가사 검색·커버·부가 정보가 원래 곡과 같은 경로로 동작하게 한다. 필러가 없으면 SMTC 소스를 그대로 전달한다.
/// Engine 코드는 바꾸지 않는다(INowPlayingSource 구현만 감싼다).
/// </summary>
public sealed class FillerAwareNowPlaying : INowPlayingSource
{
    /// <summary>필러 곡을 나타내는 재생 소스 ID.</summary>
    public const string SourceAppId = "Mutefy";

    private readonly NowPlayingService _inner;
    private readonly object _gate = new();
    private FillerNowPlaying.Track? _filler;
    private TrackInfo? _track;
    private bool _playing;

    public FillerAwareNowPlaying(NowPlayingService inner)
    {
        _inner = inner;
        _track = _inner.CurrentTrack;
        _playing = _inner.IsPlaying;

        _inner.TrackChanged += _ => Refresh();
        _inner.IsPlayingChanged += _ => Refresh();

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
        {
            var filler = FillerNowPlaying.TryRead();
            lock (_gate) _filler = filler;
            Refresh();
        };
        timer.Start();
    }

    /// <summary>지금 재생 중인 필러 곡. 없으면 null.</summary>
    public FillerNowPlaying.Track? Filler
    {
        get { lock (_gate) return _filler; }
    }

    public TrackInfo? CurrentTrack
    {
        get { lock (_gate) return _track; }
    }

    public bool IsPlaying
    {
        get { lock (_gate) return _playing; }
    }

    public event Action<TrackInfo?>? TrackChanged;
    public event Action<bool>? IsPlayingChanged;

    public TimeSpan? GetEstimatedPosition()
    {
        if (Filler is { } filler)
        {
            var position = DateTimeOffset.UtcNow - filler.StartedAtUtc;
            return position < TimeSpan.Zero ? TimeSpan.Zero : position;
        }
        return _inner.GetEstimatedPosition();
    }

    public PlaybackControls GetControls() =>
        Filler is null ? _inner.GetControls() : PlaybackControls.None;

    public Task<bool> TogglePlayPauseAsync() =>
        Filler is null ? _inner.TogglePlayPauseAsync() : Task.FromResult(false);

    public Task<bool> SkipNextAsync() =>
        Filler is null ? _inner.SkipNextAsync() : Task.FromResult(false);

    public Task<bool> SkipPreviousAsync() =>
        Filler is null ? _inner.SkipPreviousAsync() : Task.FromResult(false);

    /// <summary>위젯 커버. 필러 곡 중이면 태그의 커버만 쓴다 — SMTC 커버는 광고의 것이다.</summary>
    public Task<byte[]?> GetThumbnailAsync()
    {
        if (Filler is { } filler) return Task.FromResult(FillerNowPlaying.ReadCover(filler));
        return _inner.GetThumbnailAsync();
    }

    private void Refresh()
    {
        TrackInfo? track;
        bool playing;
        bool trackChanged;
        bool playingChanged;

        lock (_gate)
        {
            track = _filler is { } f
                ? new TrackInfo(f.Title, f.Artist, f.Album, f.Duration, SourceAppId)
                : _inner.CurrentTrack;
            playing = _filler is not null || _inner.IsPlaying;
            trackChanged = !Equals(track, _track);
            playingChanged = playing != _playing;
            _track = track;
            _playing = playing;
        }

        if (trackChanged) TrackChanged?.Invoke(track);
        if (playingChanged) IsPlayingChanged?.Invoke(playing);
    }
}
