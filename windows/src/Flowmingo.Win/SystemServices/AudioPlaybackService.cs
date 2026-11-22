using System.Diagnostics.CodeAnalysis;
using System.IO;
using Flowmingo.WinKit.Audio;
using NAudio.Wave;

namespace Flowmingo.Win.SystemServices;

/// <summary>
/// Built-in audio playback service for History recordings (.wav and .m4a) using NAudio.
/// </summary>
public sealed class AudioPlaybackService : IAudioPlaybackService
{
    private readonly object _gate = new();
    private WaveOutEvent? _waveOut;
    private AudioFileReader? _reader;
    private Guid? _playingRecordId;
    private bool _disposed;

    public event EventHandler? PlaybackStateChanged;

    public Guid? PlayingRecordId
    {
        get
        {
            lock (_gate)
            {
                return _playingRecordId;
            }
        }
    }

    public bool IsPlaying
    {
        get
        {
            lock (_gate)
            {
                return _waveOut?.PlaybackState == PlaybackState.Playing;
            }
        }
    }

    public TimeSpan Position
    {
        get
        {
            lock (_gate)
            {
                return _reader?.CurrentTime ?? TimeSpan.Zero;
            }
        }
    }

    public TimeSpan Duration
    {
        get
        {
            lock (_gate)
            {
                return _reader?.TotalTime ?? TimeSpan.Zero;
            }
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Playback errors on missing/corrupt audio files should cleanly stop without crashing the UI.")]
    public void TogglePlay(Guid recordId, string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_playingRecordId == recordId && _waveOut is not null)
            {
                if (_waveOut.PlaybackState == PlaybackState.Playing)
                {
                    _waveOut.Pause();
                }
                else
                {
                    _waveOut.Play();
                }
            }
            else
            {
                StopInternalLocked();

                if (File.Exists(filePath))
                {
                    AudioFileReader? reader = null;
                    WaveOutEvent? waveOut = null;
                    try
                    {
                        reader = new AudioFileReader(filePath);
                        waveOut = new WaveOutEvent();
                        waveOut.PlaybackStopped += OnPlaybackStopped;
                        waveOut.Init(reader);

                        _reader = reader;
                        _waveOut = waveOut;
                        _playingRecordId = recordId;
                        reader = null;
                        waveOut = null;

                        _waveOut.Play();
                    }
                    catch (Exception)
                    {
                        StopInternalLocked();
                    }
                    finally
                    {
                        if (waveOut is not null)
                        {
                            waveOut.PlaybackStopped -= OnPlaybackStopped;
                            waveOut.Dispose();
                        }

                        reader?.Dispose();
                    }
                }
            }
        }

        // Always raise events outside _gate to avoid lock-ordering deadlocks with UI handlers.
        RaiseStateChanged();
    }

    public void StopPlayback()
    {
        lock (_gate)
        {
            StopInternalLocked();
        }

        RaiseStateChanged();
    }

    public void Seek(TimeSpan position)
    {
        bool sought = false;
        lock (_gate)
        {
            if (_reader is not null)
            {
                TimeSpan clamped = position < TimeSpan.Zero
                    ? TimeSpan.Zero
                    : position > _reader.TotalTime
                        ? _reader.TotalTime
                        : position;
                _reader.CurrentTime = clamped;
                sought = true;
            }
        }

        if (sought)
        {
            RaiseStateChanged();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            StopInternalLocked();
        }
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        lock (_gate)
        {
            if (_reader is not null && _reader.Position >= _reader.Length)
            {
                StopInternalLocked();
            }
        }

        RaiseStateChanged();
    }

    private void StopInternalLocked()
    {
        if (_waveOut is not null)
        {
            _waveOut.PlaybackStopped -= OnPlaybackStopped;
            _waveOut.Stop();
            _waveOut.Dispose();
            _waveOut = null;
        }

        _reader?.Dispose();
        _reader = null;
        _playingRecordId = null;
    }

    private void RaiseStateChanged() => PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
}
