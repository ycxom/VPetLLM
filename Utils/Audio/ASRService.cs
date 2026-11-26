using System.Runtime.Versioning;
using NAudio.Wave;

namespace VPetLLM.Utils.Audio
{
    public class ASRService : IASRService
    {
        private const int MaxPcmBytes = 25 * 1024 * 1024 - 1024;
        private static readonly WaveFormat RecordingFormat = new(16000, 16, 1);
        private readonly object _recordingLock = new();
        private Setting _settings;
        private Setting.ASRSetting _asrSettings;
        private Recording? _recording;
        private ASRCoreBase? _asrCore;
        private bool _disposed;

        private sealed class Recording(IWaveIn input) : IDisposable
        {
            public IWaveIn Input { get; } = input;
            public MemoryStream Stream { get; } = new();
            public WaveFileWriter Writer { get; private set; } = null!;
            public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<string?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool StopRequested { get; set; }
            public bool LimitReached { get; set; }

            public void OpenWriter() => Writer = new WaveFileWriter(Stream, RecordingFormat);

            public void Dispose()
            {
                try
                {
                    Input.Dispose();
                }
                finally
                {
                    Writer?.Dispose();
                    Stream.Dispose();
                }
            }
        }

        public event EventHandler<string>? TranscriptionCompleted;
        public event EventHandler<Exception>? TranscriptionError;
        public event EventHandler? RecordingStarted;
        public event EventHandler? RecordingStopped;

        public bool IsRecording
        {
            get
            {
                lock (_recordingLock)
                    return _recording is { StopRequested: false };
            }
        }

        public string ProviderName => _asrSettings?.Provider ?? "Unknown";
        public bool IsEnabled => _asrSettings?.IsEnabled ?? false;

        public ASRService(Setting settings)
        {
            _settings = settings;
            _asrSettings = settings.ASR;
            InitializeASRCore();
        }

        private void InitializeASRCore()
        {
            switch (_asrSettings.Provider)
            {
                case "OpenAI":
                    _asrCore = new OpenAIASRCore(_settings);
                    break;
                case "Soniox":
                    _asrCore = new SonioxASRCore(_settings);
                    break;
                case "Free":
                    _asrCore = new FreeASRCore(_settings);
                    break;
                default:
                    Logger.Log($"ASR: 未知的提供商: {_asrSettings.Provider}");
                    break;
            }
        }

        public void UpdateSettings(Setting settings)
        {
            _settings = settings;
            _asrSettings = settings.ASR;
            InitializeASRCore();
        }

        public static IReadOnlyList<(int DeviceNumber, string Name)> GetRecordingDevices() =>
            OperatingSystem.IsWindows() ? GetWaveInDevices() : FfmpegMicrophone.GetRecordingDevices();

        [SupportedOSPlatform("windows")]
        private static IReadOnlyList<(int DeviceNumber, string Name)> GetWaveInDevices() =>
            Enumerable.Range(0, WaveInEvent.DeviceCount)
                .Select(index => (index, WaveInEvent.GetCapabilities(index).ProductName)).ToArray();

        public static void RefreshDeviceList() => FfmpegMicrophone.RefreshDevices();

        public void StartRecording()
        {
            Recording? recording = null;
            try
            {
                lock (_recordingLock)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (_recording is not null)
                        return;

                    int deviceNumber = _asrSettings.RecordingDeviceNumber;
                    IWaveIn input = OperatingSystem.IsWindows()
                        ? new WaveInEvent { DeviceNumber = deviceNumber, BufferMilliseconds = 50 }
                        : new FfmpegMicrophone(deviceNumber);
                    recording = new Recording(input);
                    input.WaveFormat = RecordingFormat;
                    recording.OpenWriter();
                    input.DataAvailable += (_, args) => OnAudioData(recording, args);
                    input.RecordingStopped += async (_, args) => await CompleteRecordingAsync(recording, args.Exception);
                    _recording = recording;
                    input.StartRecording();
                    Logger.Log($"ASR: Recording started on device #{deviceNumber}");
                }
                RecordingStarted?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                if (recording is not null)
                {
                    lock (_recordingLock)
                    {
                        if (ReferenceEquals(_recording, recording))
                            _recording = null;
                    }
                    DisposeRecording(recording);
                }
                Logger.Log($"ASR: Error starting recording: {ex.Message}");
                TranscriptionError?.Invoke(this, new InvalidOperationException($"启动录音失败: {ex.Message}", ex));
            }
            finally
            {
                recording?.Started.TrySetResult();
            }
        }

        private void OnAudioData(Recording recording, WaveInEventArgs args)
        {
            lock (_recordingLock)
            {
                if (!ReferenceEquals(_recording, recording) || recording.LimitReached)
                    return;

                int available = MaxPcmBytes - (int)recording.Writer.Length;
                int count = Math.Min(args.BytesRecorded, available);
                if (count > 0)
                    recording.Writer.Write(args.Buffer, 0, count);
                if (count == available)
                {
                    recording.LimitReached = true;
                    _ = Task.Run(() => RequestStop(recording));
                }
            }
        }

        public void StopRecording() => RequestStop();

        private Task<string?> RequestStop(Recording? expected = null)
        {
            Recording? recording;
            lock (_recordingLock)
            {
                recording = _recording;
                if (recording is null || (expected is not null && !ReferenceEquals(recording, expected)))
                    return Task.FromResult<string?>(null);

                if (recording.StopRequested)
                    return recording.Result.Task;

                recording.StopRequested = true;
            }

            try
            {
                RecordingStopped?.Invoke(this, EventArgs.Empty);
                lock (_recordingLock)
                {
                    if (ReferenceEquals(_recording, recording))
                        recording.Input.StopRecording();
                }
            }
            catch (Exception ex)
            {
                _ = CompleteRecordingAsync(recording, ex);
            }
            finally
            {
                recording.Stopped.TrySetResult();
            }
            return recording.Result.Task;
        }

        private async Task CompleteRecordingAsync(Recording recording, Exception? captureError)
        {
            await recording.Started.Task.ConfigureAwait(false);
            lock (_recordingLock)
            {
                if (!ReferenceEquals(_recording, recording))
                    return;
                _recording = null;
            }

            string? result = null;
            try
            {
                byte[] audioData;
                try
                {
                    if (recording.StopRequested)
                        await recording.Stopped.Task.ConfigureAwait(false);
                    else
                        RecordingStopped?.Invoke(this, EventArgs.Empty);

                    if (captureError is not null)
                        throw captureError;
                    if (recording.Writer.Length < RecordingFormat.BlockAlign)
                        throw new InvalidOperationException("没有录制到音频数据");

                    recording.Writer.Dispose();
                    audioData = recording.Stream.ToArray();
                }
                finally
                {
                    DisposeRecording(recording);
                }

                Logger.Log($"ASR: Processing {audioData.Length} audio bytes");
                string transcription = await TranscribeAudio(audioData);
                if (string.IsNullOrWhiteSpace(transcription))
                    throw new InvalidOperationException("未识别到语音内容");

                result = transcription;
                TranscriptionCompleted?.Invoke(this, transcription);
            }
            catch (Exception ex)
            {
                Logger.Log($"ASR: Error processing recording: {ex.Message}");
                TranscriptionError?.Invoke(this, new InvalidOperationException($"处理录音失败: {ex.Message}", ex));
            }
            finally
            {
                recording.Result.TrySetResult(result);
            }
        }

        private async Task<string> TranscribeAudio(byte[] audioData)
        {
            Logger.Log($"ASR: Sending audio to {_asrSettings.Provider} service...");
            var core = _asrCore ?? throw new InvalidOperationException("ASR Core 未初始化");
            return await core.TranscribeAsync(audioData);
        }

        public async Task<List<Setting.SonioxModelInfo>> FetchSonioxModels()
        {
            try
            {
                if (_asrCore is SonioxASRCore sonioxCore)
                {
                    var models = await sonioxCore.GetModelsWithDetailsAsync();
                    Logger.Log($"ASR: Fetched {models.Count} Soniox models with details");
                    return models;
                }
                Logger.Log("ASR: Current provider is not Soniox");
            }
            catch (Exception ex)
            {
                Logger.Log($"ASR: Error fetching Soniox models: {ex.Message}");
            }
            return new List<Setting.SonioxModelInfo>();
        }

        public async Task<string?> TranscribeAsync(byte[] audioData)
        {
            if (!IsEnabled || audioData is null || audioData.Length == 0)
                return null;

            try
            {
                return await TranscribeAudio(audioData);
            }
            catch (Exception ex)
            {
                Logger.Log($"ASR: TranscribeAsync error: {ex.Message}");
                TranscriptionError?.Invoke(this, ex);
                return null;
            }
        }

        public async Task<string?> TranscribeAsync(Stream audioStream)
        {
            if (!IsEnabled || audioStream is null)
                return null;

            try
            {
                using var memoryStream = new MemoryStream();
                await audioStream.CopyToAsync(memoryStream);
                return await TranscribeAsync(memoryStream.ToArray());
            }
            catch (Exception ex)
            {
                Logger.Log($"ASR: TranscribeAsync (stream) error: {ex.Message}");
                TranscriptionError?.Invoke(this, ex);
                return null;
            }
        }

        public async Task<string?> StopRecordingAsync()
        {
            try
            {
                return await RequestStop().WaitAsync(TimeSpan.FromSeconds(60));
            }
            catch (TimeoutException)
            {
                Logger.Log("ASR: StopRecordingAsync timed out");
                return null;
            }
        }

        public void CancelRecording() => DiscardRecording(false);

        public void Dispose() => DiscardRecording(true);

        private void DiscardRecording(bool disposing)
        {
            Recording? recording;
            lock (_recordingLock)
            {
                _disposed |= disposing;
                recording = _recording;
                _recording = null;
            }
            if (recording is null)
                return;

            DisposeRecording(recording);
            recording.Result.TrySetResult(null);
            if (!disposing && !recording.StopRequested)
                RecordingStopped?.Invoke(this, EventArgs.Empty);
        }

        private static void DisposeRecording(Recording recording)
        {
            try
            {
                recording.Dispose();
            }
            catch (Exception ex)
            {
                Logger.Log($"ASR: Error during cleanup: {ex.Message}");
            }
        }
    }
}
