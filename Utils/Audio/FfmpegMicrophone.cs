using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using NAudio.Wave;

namespace VPetLLM.Utils.Audio
{
    internal sealed class FfmpegMicrophone(int deviceNumber) : IWaveIn
    {
        private sealed record Input(string Format, string Address, string Name);

        private const int MaxRecordingSeconds = 780;
        private static readonly object DeviceLock = new();
        private static Input[]? _devices;
        private readonly object _processLock = new();
        private Process? _process;
        private bool _stopping;

        public WaveFormat WaveFormat { get; set; } = new(16000, 16, 1);
        public event EventHandler<WaveInEventArgs>? DataAvailable;
        public event EventHandler<StoppedEventArgs>? RecordingStopped;

        internal static IReadOnlyList<(int DeviceNumber, string Name)> GetRecordingDevices() =>
            GetInputs().Select((input, index) => (index, input.Name)).ToArray();

        internal static void RefreshDevices()
        {
            lock (DeviceLock)
                _devices = null;
        }

        public void StartRecording()
        {
            var inputs = GetInputs();
            if (deviceNumber < 0 || deviceNumber >= inputs.Length)
                throw new InvalidOperationException($"Recording device #{deviceNumber} is unavailable. Refresh the device list or use the default device.");

            var input = inputs[deviceNumber];
            lock (_processLock)
            {
                var process = StartCapture(input);
                _process = process;
                _ = Task.Run(() => ReadCaptureAsync(process, deviceNumber == 0 && OperatingSystem.IsLinux()));
                _ = EndIfBlockedAsync(process, TimeSpan.FromSeconds(MaxRecordingSeconds + 30));
            }
        }

        public void StopRecording()
        {
            lock (_processLock)
            {
                _stopping = true;
                if (_process is null || _process.HasExited)
                    return;

                try
                {
                    _process.StandardInput.WriteLine("q");
                    _process.StandardInput.Flush();
                }
                catch (IOException)
                {
                    Terminate(_process);
                    return;
                }

                _ = EndIfBlockedAsync(_process, TimeSpan.FromSeconds(3));
            }
        }

        public void Dispose()
        {
            lock (_processLock)
            {
                _stopping = true;
                if (_process is not null)
                    Terminate(_process);
            }
        }

        private async Task EndIfBlockedAsync(Process process, TimeSpan timeout)
        {
            try
            {
                await process.WaitForExitAsync().WaitAsync(timeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                lock (_processLock)
                {
                    if (ReferenceEquals(_process, process))
                        Terminate(process);
                }
            }
        }

        private Process StartCapture(Input input)
        {
            try
            {
                return StartProcess("ffmpeg", true, "-hide_banner", "-loglevel", "error",
                    "-f", input.Format, "-i", input.Address, "-map", "0:a:0",
                    "-ac", "1", "-ar", "16000", "-t", MaxRecordingSeconds.ToString(global::System.Globalization.CultureInfo.InvariantCulture), "-f", "s16le", "pipe:1");
            }
            catch (Win32Exception ex)
            {
                throw new InvalidOperationException("Microphone capture requires FFmpeg installed on PATH.", ex);
            }
        }

        private async Task ReadCaptureAsync(Process process, bool tryAlsa)
        {
            Exception? failure = null;
            try
            {
                var buffer = new byte[8192];
                var errorTask = ReadErrorsAsync(process.StandardError);
                var hasAudio = false;
                int bytesRead;
                while ((bytesRead = await process.StandardOutput.BaseStream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                {
                    hasAudio = true;
                    DataAvailable?.Invoke(this, new WaveInEventArgs(buffer, bytesRead));
                }

                await process.WaitForExitAsync().ConfigureAwait(false);
                var errors = await errorTask.ConfigureAwait(false);
                lock (_processLock)
                {
                    if (!_stopping && process.ExitCode != 0)
                    {
                        if (tryAlsa && !hasAudio)
                        {
                            var fallback = StartCapture(new("alsa", "default", "ALSA default"));
                            _process = fallback;
                            _ = Task.Run(() => ReadCaptureAsync(fallback, false));
                            _ = EndIfBlockedAsync(fallback, TimeSpan.FromSeconds(MaxRecordingSeconds + 30));
                            return;
                        }

                        failure = new InvalidOperationException($"FFmpeg could not capture microphone audio: {errors.Trim()}");
                    }
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                lock (_processLock)
                {
                    Terminate(process);
                    if (ReferenceEquals(_process, process))
                        _process = null;
                    process.Dispose();
                }
            }

            RecordingStopped?.Invoke(this, new StoppedEventArgs(failure));
        }

        private static Input[] GetInputs()
        {
            lock (DeviceLock)
            {
                if (_devices is not null)
                    return _devices;

                if (OperatingSystem.IsMacOS())
                {
                    var devices = new List<Input> { new("avfoundation", ":default", "Default microphone") };
                    var listing = QueryDevices("ffmpeg", "-hide_banner", "-f", "avfoundation", "-list_devices", "true", "-i", "");
                    var audioSection = false;
                    foreach (var line in listing.Split('\n'))
                    {
                        if (line.Contains("AVFoundation audio devices:", StringComparison.Ordinal))
                            audioSection = true;
                        if (!audioSection)
                            continue;

                        var match = Regex.Match(line, @"^\[AVFoundation[^\]]*\]\s+\[(\d+)\]\s+(.+)$");
                        if (match.Success)
                            devices.Add(new("avfoundation", $":{match.Groups[1].Value}", match.Groups[2].Value.Trim()));
                    }
                    return _devices = devices.ToArray();
                }

                if (OperatingSystem.IsLinux())
                {
                    var devices = new List<Input> { new("pulse", "default", "Default microphone") };
                    foreach (var line in QueryDevices("pactl", "list", "short", "sources").Split('\n'))
                    {
                        var columns = line.Split('\t');
                        if (columns.Length >= 2 && !columns[1].EndsWith(".monitor", StringComparison.Ordinal))
                            devices.Add(new("pulse", columns[1], columns[1]));
                    }
                    foreach (var line in QueryDevices("arecord", "-L").Split('\n'))
                    {
                        var address = line.TrimEnd();
                        if (address.StartsWith("hw:", StringComparison.Ordinal) || address.StartsWith("plughw:", StringComparison.Ordinal))
                            devices.Add(new("alsa", address, address));
                    }
                    return _devices = devices.Take(1).Concat(devices.Skip(1).OrderBy(input => input.Format).ThenBy(input => input.Address, StringComparer.Ordinal)).ToArray();
                }

                throw new PlatformNotSupportedException("Microphone capture is supported on Windows, Linux and macOS.");
            }
        }

        private static string QueryDevices(string tool, params string[] args)
        {
            try
            {
                using var process = StartProcess(tool, false, args);
                var output = process.StandardOutput.ReadToEndAsync();
                var errors = process.StandardError.ReadToEndAsync();
                if (Task.WhenAll(output, errors, process.WaitForExitAsync()).Wait(TimeSpan.FromSeconds(1.5)))
                    return output.Result + "\n" + errors.Result;

                Terminate(process);
            }
            catch (Win32Exception) { }
            catch (AggregateException) { }
            return string.Empty;
        }

        private static Process StartProcess(string tool, bool writeInput, params string[] args)
        {
            var info = new ProcessStartInfo(tool)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = writeInput,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in args)
                info.ArgumentList.Add(arg);
            return Process.Start(info) ?? throw new InvalidOperationException($"Could not start {tool}.");
        }

        private static async Task<string> ReadErrorsAsync(StreamReader reader)
        {
            var buffer = new char[1024];
            var result = new global::System.Text.StringBuilder();
            int length;
            while ((length = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                result.Append(buffer, 0, length);
                if (result.Length > 4096)
                    result.Remove(0, result.Length - 4096);
            }
            return result.ToString();
        }

        private static void Terminate(Process process)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception ex)
            {
                Logger.Log($"ASR: Unable to stop {process.StartInfo.FileName}: {ex.Message}");
            }
        }
    }
}
