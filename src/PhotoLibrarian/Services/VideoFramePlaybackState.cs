// Copyright (c) Duncan Lawler. All Rights Reserved.
using Windows.Media.Playback;

namespace PhotoLibrarian.Services;

internal enum VideoFramePlaybackEvent { Opened, StateChanged, PositionChanged, SeekStarted, SeekCompleted, Ended }

/// <summary>Certifies a paused position and invalidates in-flight saves when playback moves.</summary>
internal sealed class VideoFramePlaybackState
{
    private readonly object _gate = new();
    private bool _opened;
    private bool _seeking;
    private MediaPlaybackState _lastState;
    private TimeSpan? _settledPosition;
    private long _revision;

    internal bool Observe(VideoFramePlaybackEvent signal,
        Func<(MediaPlaybackState State, TimeSpan Position)> getPlayback, TimeSpan? naturalEnd = null)
    {
        lock (_gate)
        {
            var (state, position) = getPlayback();
            bool paused = state == MediaPlaybackState.Paused;
            switch (signal)
            {
                case VideoFramePlaybackEvent.Opened:
                    _opened = true;
                    _lastState = state;
                    if (paused && position == TimeSpan.Zero && !_seeking)
                        _settledPosition = position;
                    break;
                case VideoFramePlaybackEvent.StateChanged:
                    // A transition from playing establishes a normal pause, not a seek completion.
                    if (paused && _lastState == MediaPlaybackState.Playing && !_seeking)
                        _settledPosition = position;
                    else if (!paused && state == MediaPlaybackState.Playing)
                        _settledPosition = null;
                    _lastState = state;
                    break;
                case VideoFramePlaybackEvent.PositionChanged:
                    if (!paused || _settledPosition is not { } settled || settled == position) return false;
                    _seeking = true;
                    _settledPosition = null;
                    break;
                case VideoFramePlaybackEvent.SeekStarted:
                    _seeking = true;
                    _settledPosition = null;
                    break;
                case VideoFramePlaybackEvent.Ended:
                    // Windows can send MediaEnded after SeekCompleted for a seek to the
                    // exact end. That event must not invalidate the already settled final frame.
                    if (!_seeking && _settledPosition == position) return false;
                    _seeking = position <= TimeSpan.Zero || position != naturalEnd;
                    _settledPosition = _seeking ? null : position;
                    break;
                case VideoFramePlaybackEvent.SeekCompleted:
                    _seeking = false;
                    _settledPosition = position;
                    break;
            }
            _revision++;
            return true;
        }
    }

    internal bool TryGetRevision(MediaPlaybackState state, TimeSpan position, out long revision)
    {
        lock (_gate)
        {
            revision = _revision;
            return _opened && !_seeking && state == MediaPlaybackState.Paused && position == _settledPosition;
        }
    }

    internal void Invalidate()
    {
        lock (_gate) _revision++;
    }
}
