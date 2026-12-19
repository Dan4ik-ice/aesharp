using System.Diagnostics;
using MotionStudio.Core;

namespace MotionStudio.Application.Services;

/// <summary>
/// Timestamp-based frame-accurate playback scheduler running on a background thread.
/// Anchors presentation frames to a high-resolution monotonic clock so playback stays
/// synchronized to real time and degrades gracefully by skipping overdue frames if needed.
/// </summary>
public sealed class PlaybackService : IPlaybackService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(5);

    private readonly object _sync = new();
    private readonly IAudioPlaybackEngine? _audioEngine;

    private CancellationTokenSource? _playbackCts;
    private Task? _playbackLoopTask;
    private long _anchorTimestamp;
    private double _anchorSeconds;

    private double _frameRate = 29.97;
    private double _durationSeconds = 10.0;
    private long _totalFrames = 300;
    private long _currentFrame;
    private bool _isPlaying;
    private bool _isLooping = true;
    private bool _disposed;

    public bool IsPlaying
    {
        get { lock (_sync) { return _isPlaying; } }
    }

    public bool IsLooping
    {
        get { lock (_sync) { return _isLooping; } }
        set { lock (_sync) { _isLooping = value; } }
    }

    public long CurrentFrame
    {
        get { lock (_sync) { return _currentFrame; } }
    }

    public double CurrentTimeSeconds
    {
        get { lock (_sync) { return _currentFrame / _frameRate; } }
    }

    public double FrameRate
    {
        get { lock (_sync) { return _frameRate; } }
    }

    public long TotalFrames
    {
        get { lock (_sync) { return _totalFrames; } }
    }

    public double DurationSeconds
    {
        get { lock (_sync) { return _durationSeconds; } }
    }

    public string Timecode
    {
        get
        {
            long frame;
            double fps;
            lock (_sync)
            {
                frame = _currentFrame;
                fps = _frameRate;
            }

            var fpsInt = Math.Max(1, (int)Math.Round(fps));
            var frames = frame % fpsInt;
            var totalSeconds = frame / fpsInt;
            var seconds = totalSeconds % 60;
            var minutes = (totalSeconds / 60) % 60;
            var hours = totalSeconds / 3600;
            return $"{hours:00}:{minutes:00}:{seconds:00}:{frames:00}";
        }
    }

    public event EventHandler? PlaybackStateChanged;
    public event EventHandler? FrameChanged;

    public PlaybackService(IAudioPlaybackEngine? audioEngine = null)
    {
        _audioEngine = audioEngine;
    }

    public void Configure(double frameRate, TimeSpan duration)
    {
        var validFps = Math.Clamp(frameRate, 1.0, 240.0);
        var validSeconds = Math.Max(0.1, duration.TotalSeconds);

        lock (_sync)
        {
            _frameRate = validFps;
            _durationSeconds = validSeconds;
            _totalFrames = Math.Max(1, (long)Math.Round(validSeconds * validFps));
            _currentFrame = Math.Clamp(_currentFrame, 0, _totalFrames);

            if (_isPlaying)
            {
                ReanchorLocked(_currentFrame);
            }
        }

        FrameChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Play()
    {
        var changed = false;
        double startSeconds = 0.0;
        lock (_sync)
        {
            if (_disposed || _isPlaying)
            {
                return;
            }

            if (_currentFrame >= _totalFrames)
            {
                _currentFrame = 0;
            }

            _isPlaying = true;
            ReanchorLocked(_currentFrame);
            startSeconds = _currentFrame / _frameRate;
            StartLoopLocked();
            changed = true;
        }

        if (changed)
        {
            _audioEngine?.Play(startSeconds);
            PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
            FrameChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Pause()
    {
        var changed = false;
        lock (_sync)
        {
            if (!_isPlaying)
            {
                return;
            }

            _isPlaying = false;
            StopLoopLocked();
            changed = true;
        }

        if (changed)
        {
            _audioEngine?.Pause();
            PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Stop()
    {
        bool stateChanged;
        bool frameChanged;
        lock (_sync)
        {
            stateChanged = _isPlaying;
            _isPlaying = false;
            StopLoopLocked();
            frameChanged = _currentFrame != 0;
            _currentFrame = 0;
        }

        if (stateChanged)
        {
            _audioEngine?.Stop();
            PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
        }
        else if (frameChanged)
        {
            _audioEngine?.Stop();
        }

        if (frameChanged || stateChanged)
        {
            FrameChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void SeekToFrame(long frame)
    {
        bool changed;
        double targetSeconds;
        lock (_sync)
        {
            var clamped = Math.Clamp(frame, 0, _totalFrames);
            changed = _currentFrame != clamped;
            _currentFrame = clamped;
            targetSeconds = _currentFrame / _frameRate;

            if (_isPlaying)
            {
                ReanchorLocked(_currentFrame);
            }
        }

        if (changed)
        {
            _audioEngine?.Seek(targetSeconds);
            FrameChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void SeekToTime(double seconds)
    {
        long targetFrame;
        lock (_sync)
        {
            var currentSeconds = _currentFrame / _frameRate;
            if (Math.Abs(seconds - currentSeconds) < 1e-6)
            {
                return;
            }

            targetFrame = (long)Math.Round(Math.Clamp(seconds, 0.0, _durationSeconds) * _frameRate);
        }

        SeekToFrame(targetFrame);
    }

    public void StepForward()
    {
        Pause();
        SeekToFrame(CurrentFrame + 1);
    }

    public void StepBackward()
    {
        Pause();
        SeekToFrame(CurrentFrame - 1);
    }

    public void GoToStart()
    {
        Pause();
        SeekToFrame(0);
    }

    public void GoToEnd()
    {
        Pause();
        SeekToFrame(TotalFrames);
    }

    private void ReanchorLocked(long frame)
    {
        _anchorTimestamp = Stopwatch.GetTimestamp();
        _anchorSeconds = frame / _frameRate;
    }

    private void StartLoopLocked()
    {
        StopLoopLocked();
        var cts = new CancellationTokenSource();
        _playbackCts = cts;
        _playbackLoopTask = Task.Run(() => RunPlaybackLoopAsync(cts.Token));
    }

    private void StopLoopLocked()
    {
        var cts = _playbackCts;
        _playbackCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch { }
            finally
            {
                cts.Dispose();
            }
        }
    }

    private async Task RunPlaybackLoopAsync(CancellationToken ct)
    {
        try
        {
            using var periodicTimer = new PeriodicTimer(PollInterval);
            while (await periodicTimer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                AdvanceClockTick();
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on Pause/Stop/Dispose
        }
        catch
        {
            // Never allow background scheduler exceptions to tear down the process
        }
    }

    private void AdvanceClockTick()
    {
        bool frameChanged = false;
        bool stateChanged = false;
        bool looped = false;

        lock (_sync)
        {
            if (!_isPlaying || _disposed)
            {
                return;
            }

            var now = Stopwatch.GetTimestamp();
            var elapsedSeconds = Math.Max(0.0, (now - _anchorTimestamp) / (double)Stopwatch.Frequency);
            var presentationSeconds = _anchorSeconds + elapsedSeconds;
            var targetFrame = (long)Math.Floor((presentationSeconds * _frameRate) + 1e-6);

            if (targetFrame <= _currentFrame)
            {
                return;
            }

            if (targetFrame > _totalFrames)
            {
                if (_isLooping)
                {
                    _currentFrame = 0;
                    _anchorTimestamp = now;
                    _anchorSeconds = 0.0;
                    frameChanged = true;
                    looped = true;
                }
                else
                {
                    frameChanged = _currentFrame != _totalFrames;
                    _currentFrame = _totalFrames;
                    _isPlaying = false;
                    StopLoopLocked();
                    stateChanged = true;
                }
            }
            else
            {
                _currentFrame = targetFrame;
                frameChanged = true;
            }
        }

        if (looped)
        {
            _audioEngine?.Seek(0);
        }

        if (frameChanged)
        {
            FrameChanged?.Invoke(this, EventArgs.Empty);
        }

        if (stateChanged)
        {
            _audioEngine?.Stop();
            PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        Task? loopTask;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _isPlaying = false;
            loopTask = _playbackLoopTask;
            _playbackLoopTask = null;
            StopLoopLocked();
        }

        try
        {
            _audioEngine?.Stop();
        }
        catch
        {
            // Best-effort audio halt during shutdown
        }

        if (loopTask is not null)
        {
            try
            {
                loopTask.Wait(TimeSpan.FromMilliseconds(250));
            }
            catch
            {
                // Ignore cancellation/timeout during shutdown
            }
        }
    }
}
