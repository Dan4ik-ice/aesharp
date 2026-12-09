namespace MotionStudio.Core;

public interface IPlaybackService : IDisposable
{
    bool IsPlaying { get; }
    bool IsLooping { get; set; }
    long CurrentFrame { get; }
    double CurrentTimeSeconds { get; }
    double FrameRate { get; }
    long TotalFrames { get; }
    double DurationSeconds { get; }
    string Timecode { get; }

    event EventHandler? PlaybackStateChanged;
    event EventHandler? FrameChanged;

    void Configure(double frameRate, TimeSpan duration);
    void Play();
    void Pause();
    void Stop();
    void SeekToFrame(long frame);
    void SeekToTime(double seconds);
    void StepForward();
    void StepBackward();
    void GoToStart();
    void GoToEnd();
}
