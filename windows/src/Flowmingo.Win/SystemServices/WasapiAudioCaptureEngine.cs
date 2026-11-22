using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using Flowmingo.Core.Audio;
using Flowmingo.Core.Coordinator;
using Flowmingo.WinKit.Audio;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Flowmingo.Win.SystemServices;

/// <summary>
/// WASAPI capture engine converting device audio to 16kHz Mono 16-bit PCM,
/// supporting Pre-roll buffering, crash-safe streaming WAV disk writes, real-time RMS metering,
/// and deadlock-free live microphone switching.
/// </summary>
public sealed class WasapiAudioCaptureEngine : IWinAudioCaptureEngine, IDisposable
{
    private const int PreRollDurationMs = 500;
    private readonly object _gate = new();
    private readonly PreRollRingBuffer _preRoll = PreRollRingBuffer.ForDuration(PreRollDurationMs);

    private WasapiCapture? _capture;
    private MMDevice? _activeDevice;
    private BufferedWaveProvider? _resampleInput;
    private SampleToWaveProvider16? _pcm16Output;
    private StreamingWavFileWriter? _wavWriter;
    private byte[] _conversionBuffer = new byte[16_384];
    private string? _selectedMicrophoneId;
    private string _activeDeviceName = "系統預設麥克風";
    private bool _isPreRolling;
    private bool _isRecording;
    private bool _disposed;

    public event EventHandler<AudioMeterEventArgs>? MeterUpdated;

    public string? SelectedMicrophoneId
    {
        get
        {
            lock (_gate)
            {
                return _selectedMicrophoneId;
            }
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "MMDevice enumeration may fail on headless/no-audio machines; return empty list gracefully.")]
    public IReadOnlyList<AudioInputDevice> GetAvailableMicrophones()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? defaultId = null;
            try
            {
                using MMDevice defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
                defaultId = defaultDevice.ID;
            }
            catch (Exception)
            {
                // No default capture device configured.
            }

            List<AudioInputDevice> result = [];
            MMDeviceCollection devices = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
            foreach (MMDevice device in devices)
            {
                using (device)
                {
                    bool isDefault = string.Equals(device.ID, defaultId, StringComparison.OrdinalIgnoreCase);
                    result.Add(new AudioInputDevice(device.ID, device.FriendlyName, isDefault));
                }
            }

            return result;
        }
        catch (Exception)
        {
            return Array.Empty<AudioInputDevice>();
        }
    }

    public void SelectMicrophone(string? deviceId)
    {
        lock (_gate)
        {
            _selectedMicrophoneId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();
        }
    }

    public Task StartPreRollAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        string? preferredId;
        DetachedCapture oldCapture;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_isRecording || _isPreRolling)
            {
                return Task.CompletedTask;
            }

            _preRoll.Clear();
            preferredId = _selectedMicrophoneId;
            oldCapture = DetachCaptureLocked();
        }

        StopAndDisposeDetached(oldCapture);

        CaptureSession newSession = CreateCaptureSession(preferredId);
        bool committed = false;
        try
        {
            lock (_gate)
            {
                if (_disposed || _isRecording || _isPreRolling)
                {
                    // State changed while creating device; discard cleanly outside lock.
                }
                else
                {
                    AttachCaptureLocked(newSession);
                    _isPreRolling = true;
                    committed = true;
                }
            }

            if (committed)
            {
                newSession.Capture.StartRecording();
            }
        }
        catch
        {
            if (committed)
            {
                DetachedCapture failed;
                lock (_gate)
                {
                    _isPreRolling = false;
                    failed = DetachCaptureLocked();
                }

                StopAndDisposeDetached(failed);
            }
            else
            {
                StopAndDisposeDetached(new DetachedCapture(newSession.Capture, newSession.Device));
            }

            throw;
        }

        if (!committed)
        {
            StopAndDisposeDetached(new DetachedCapture(newSession.Capture, newSession.Device));
        }

        return Task.CompletedTask;
    }

    public Task DiscardPreRollAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        DetachedCapture detached = default;
        lock (_gate)
        {
            if (!_isPreRolling || _isRecording)
            {
                return Task.CompletedTask;
            }

            _isPreRolling = false;
            detached = DetachCaptureLocked();
            _preRoll.Clear();
        }

        StopAndDisposeDetached(detached);
        return Task.CompletedTask;
    }

    public Task<AudioCaptureStartInfo> StartRecordingAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        cancellationToken.ThrowIfCancellationRequested();

        string? preferredId = null;
        DetachedCapture oldCapture = default;
        StreamingWavFileWriter? oldWriter = null;
        bool needNewCapture = false;
        string deviceName = _activeDeviceName;

        StreamingWavFileWriter? newWriter = null;
        try
        {
            newWriter = new StreamingWavFileWriter(
                filePath,
                WavHeaderHelper.DefaultSampleRate,
                WavHeaderHelper.DefaultChannels,
                WavHeaderHelper.DefaultBitsPerSample);

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (_isPreRolling && _capture is not null)
                {
                    oldWriter = _wavWriter;
                    _wavWriter = newWriter;
                    newWriter = null;
                    _wavWriter.WritePreRoll(_preRoll);
                    _isPreRolling = false;
                    _isRecording = true;
                    deviceName = _activeDeviceName;
                }
                else
                {
                    preferredId = _selectedMicrophoneId;
                    oldCapture = DetachCaptureLocked();
                    oldWriter = _wavWriter;
                    _wavWriter = null;
                    _preRoll.Clear();
                    _isPreRolling = false;
                    _isRecording = false;
                    needNewCapture = true;
                }
            }

            oldWriter?.Dispose();
            oldWriter = null;
            StopAndDisposeDetached(oldCapture);
            oldCapture = default;

            if (!needNewCapture)
            {
                return Task.FromResult(new AudioCaptureStartInfo(deviceName));
            }

            CaptureSession newSession = CreateCaptureSession(preferredId);
            bool committed = false;
            try
            {
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    AttachCaptureLocked(newSession);
                    _wavWriter = newWriter;
                    newWriter = null;
                    _isRecording = true;
                    deviceName = _activeDeviceName;
                    committed = true;
                }

                newSession.Capture.StartRecording();
                return Task.FromResult(new AudioCaptureStartInfo(deviceName));
            }
            catch
            {
                if (committed)
                {
                    DetachedCapture failedCapture;
                    StreamingWavFileWriter? failedWriter;
                    lock (_gate)
                    {
                        _isRecording = false;
                        failedWriter = _wavWriter;
                        _wavWriter = null;
                        failedCapture = DetachCaptureLocked();
                    }

                    StopAndDisposeDetached(failedCapture);
                    failedWriter?.Dispose();
                }
                else
                {
                    StopAndDisposeDetached(new DetachedCapture(newSession.Capture, newSession.Device));
                }

                throw;
            }
        }
        finally
        {
            newWriter?.Dispose();
            StopAndDisposeDetached(oldCapture);
        }
    }

    public Task<AudioCaptureStopInfo> StopRecordingAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        DetachedCapture detached;
        lock (_gate)
        {
            _isRecording = false;
            _isPreRolling = false;
            detached = DetachCaptureLocked();
        }

        // CRITICAL: Stop and join WASAPI capture thread OUTSIDE _gate to avoid lock-ordering deadlock
        // with OnCaptureDataAvailable / OnCaptureRecordingStopped callbacks.
        StopAndDisposeDetached(detached);

        double durationSeconds = 0.0;
        long fileSizeBytes = 0;

        lock (_gate)
        {
            if (_wavWriter is not null)
            {
                WavFileInfo info = _wavWriter.FinalizeFile();
                string path = _wavWriter.FilePath;
                _wavWriter.Dispose();
                _wavWriter = null;

                durationSeconds = info.DurationSeconds;
                fileSizeBytes = File.Exists(path) ? new FileInfo(path).Length : 0;
            }

            _preRoll.Clear();
        }

        return Task.FromResult(new AudioCaptureStopInfo(durationSeconds, fileSizeBytes));
    }

    public Task<AudioCaptureStopInfo> CancelRecordingAsync(CancellationToken cancellationToken = default) =>
        StopRecordingAsync(cancellationToken);

    public Task<string> SwitchActiveMicrophoneAsync(
        string? deviceId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        string? normalizedId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();
        bool wasActive;
        DetachedCapture oldCapture = default;
        string currentMicName;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _selectedMicrophoneId = normalizedId;
            wasActive = _isRecording || _isPreRolling;
            currentMicName = _activeDeviceName;
            if (wasActive)
            {
                // Keep _wavWriter open so zero audio is lost during device hot-swap.
                oldCapture = DetachCaptureLocked();
            }
        }

        if (!wasActive)
        {
            return Task.FromResult(currentMicName);
        }

        StopAndDisposeDetached(oldCapture);

        CaptureSession newSession = CreateCaptureSession(normalizedId);
        bool committed = false;
        try
        {
            lock (_gate)
            {
                if (!_disposed && (_isRecording || _isPreRolling))
                {
                    AttachCaptureLocked(newSession);
                    currentMicName = _activeDeviceName;
                    committed = true;
                }
            }

            if (committed)
            {
                newSession.Capture.StartRecording();
            }
            else
            {
                StopAndDisposeDetached(new DetachedCapture(newSession.Capture, newSession.Device));
            }

            return Task.FromResult(currentMicName);
        }
        catch
        {
            if (committed)
            {
                DetachedCapture failed;
                lock (_gate)
                {
                    failed = DetachCaptureLocked();
                }

                StopAndDisposeDetached(failed);
            }
            else
            {
                StopAndDisposeDetached(new DetachedCapture(newSession.Capture, newSession.Device));
            }

            throw;
        }
    }

    public void Dispose()
    {
        DetachedCapture detached;
        StreamingWavFileWriter? writer;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _isRecording = false;
            _isPreRolling = false;
            detached = DetachCaptureLocked();
            writer = _wavWriter;
            _wavWriter = null;
        }

        // Stop capture thread BEFORE disposing writer and outside _gate to prevent deadlock.
        StopAndDisposeDetached(detached);
        writer?.Dispose();
    }

    private static CaptureSession CreateCaptureSession(string? preferredDeviceId)
    {
        using var enumerator = new MMDeviceEnumerator();
        MMDevice? targetDevice = ResolveDevice(enumerator, preferredDeviceId);
        if (targetDevice is null)
        {
            throw new InvalidOperationException("找不到可用的麥克風錄音裝置。");
        }

        WasapiCapture? capture = null;
        try
        {
            string deviceName = targetDevice.FriendlyName;
            capture = new WasapiCapture(targetDevice);
            WaveFormat sourceFormat = capture.WaveFormat;

            var buffered = new BufferedWaveProvider(sourceFormat)
            {
                DiscardOnBufferOverflow = true,
                ReadFully = false,
            };

            ISampleProvider sampleProvider = buffered.ToSampleProvider();
            if (sampleProvider.WaveFormat.Channels == 2)
            {
                sampleProvider = new StereoToMonoSampleProvider(sampleProvider)
                {
                    LeftVolume = 0.5f,
                    RightVolume = 0.5f,
                };
            }
            else if (sampleProvider.WaveFormat.Channels > 2)
            {
                sampleProvider = new MultiChannelToMonoSampleProvider(sampleProvider);
            }

            if (sampleProvider.WaveFormat.SampleRate != WavHeaderHelper.DefaultSampleRate)
            {
                sampleProvider = new WdlResamplingSampleProvider(
                    sampleProvider,
                    WavHeaderHelper.DefaultSampleRate);
            }

            var pcm16Output = new SampleToWaveProvider16(sampleProvider);
            var session = new CaptureSession(capture, targetDevice, buffered, pcm16Output, deviceName);
            capture = null;
            targetDevice = null;
            return session;
        }
        finally
        {
            capture?.Dispose();
            targetDevice?.Dispose();
        }
    }

    private void AttachCaptureLocked(CaptureSession session)
    {
        _activeDeviceName = session.DeviceName;
        _activeDevice = session.Device;
        _resampleInput = session.ResampleInput;
        _pcm16Output = session.Pcm16Output;
        _capture = session.Capture;
        session.Capture.DataAvailable += OnCaptureDataAvailable;
        session.Capture.RecordingStopped += OnCaptureRecordingStopped;
    }

    private DetachedCapture DetachCaptureLocked()
    {
        WasapiCapture? capture = _capture;
        MMDevice? device = _activeDevice;
        _capture = null;
        _activeDevice = null;
        _resampleInput = null;
        _pcm16Output = null;

        if (capture is not null)
        {
            capture.DataAvailable -= OnCaptureDataAvailable;
            capture.RecordingStopped -= OnCaptureRecordingStopped;
        }

        return new DetachedCapture(capture, device);
    }

    private static void StopAndDisposeDetached(DetachedCapture detached)
    {
        if (detached.Capture is not null)
        {
            try
            {
                detached.Capture.StopRecording();
            }
            catch (InvalidOperationException)
            {
                // Ignore if already stopped.
            }

            detached.Capture.Dispose();
        }

        detached.Device?.Dispose();
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "WASAPI audio callback must not throw on audio capture thread.")]
    private void OnCaptureDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0)
        {
            return;
        }

        float rmsDbfs = SilentMicWatchdog.FloorDbfs;
        bool hasSamples = false;

        lock (_gate)
        {
            if (_resampleInput is null || _pcm16Output is null)
            {
                return;
            }

            try
            {
                _resampleInput.AddSamples(e.Buffer, 0, e.BytesRecorded);

                int bytesRead;
                while ((bytesRead = _pcm16Output.Read(_conversionBuffer, 0, _conversionBuffer.Length)) > 0)
                {
                    ReadOnlySpan<byte> pcmSpan = _conversionBuffer.AsSpan(0, bytesRead);
                    rmsDbfs = SilentMicWatchdog.ComputeRmsDbfsFromPcm16(pcmSpan);
                    hasSamples = true;

                    if (_isRecording && _wavWriter is not null)
                    {
                        _wavWriter.WritePcm(pcmSpan);
                    }
                    else if (_isPreRolling)
                    {
                        _preRoll.Write(pcmSpan);
                    }
                }
            }
            catch (Exception)
            {
                // Ignore transient buffer conversion errors during device stop/switch.
            }
        }

        if (hasSamples)
        {
            double nowSeconds = (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
            MeterUpdated?.Invoke(
                this,
                new AudioMeterEventArgs(rmsDbfs, SilentMicWatchdog.NormalizeLevel(rmsDbfs), nowSeconds));
        }
    }

    private void OnCaptureRecordingStopped(object? sender, StoppedEventArgs e)
    {
        // Flush any buffered bytes to disk if an unexpected device disconnect occurred.
        lock (_gate)
        {
            _wavWriter?.FlushToDisk();
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Fallback gracefully to default communications/console capture device if preferred device is unplugged.")]
    private static MMDevice? ResolveDevice(MMDeviceEnumerator enumerator, string? preferredDeviceId)
    {
        if (!string.IsNullOrWhiteSpace(preferredDeviceId))
        {
            try
            {
                MMDevice specific = enumerator.GetDevice(preferredDeviceId);
                if (specific.State == DeviceState.Active)
                {
                    return specific;
                }

                specific.Dispose();
            }
            catch (Exception)
            {
                // Preferred mic disconnected; fall back to system default.
            }
        }

        try
        {
            return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
        }
        catch (Exception)
        {
            try
            {
                return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    private readonly record struct DetachedCapture(WasapiCapture? Capture, MMDevice? Device);

    private sealed record CaptureSession(
        WasapiCapture Capture,
        MMDevice Device,
        BufferedWaveProvider ResampleInput,
        SampleToWaveProvider16 Pcm16Output,
        string DeviceName);

    /// <summary>
    /// Downmixes multi-channel (&gt;2 ch) audio interfaces by averaging all channels into mono
    /// so microphones connected to any input channel (e.g., XLR ch 2/3/4) are preserved.
    /// </summary>
    private sealed class MultiChannelToMonoSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly int _channels;
        private float[] _sourceBuffer = [];

        public MultiChannelToMonoSampleProvider(ISampleProvider source)
        {
            _source = source;
            _channels = source.WaveFormat.Channels;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            int required = count * _channels;
            if (_sourceBuffer.Length < required)
            {
                _sourceBuffer = new float[required];
            }

            int samplesRead = _source.Read(_sourceBuffer, 0, required);
            int framesRead = samplesRead / _channels;
            float invChannels = 1.0f / _channels;

            for (int frame = 0; frame < framesRead; frame++)
            {
                float sum = 0f;
                int baseIndex = frame * _channels;
                for (int ch = 0; ch < _channels; ch++)
                {
                    sum += _sourceBuffer[baseIndex + ch];
                }

                buffer[offset + frame] = sum * invChannels;
            }

            return framesRead;
        }
    }
}
