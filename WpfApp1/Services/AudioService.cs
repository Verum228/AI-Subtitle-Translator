using System;
using System.IO;
using NAudio.Wave;
using NAudio.CoreAudioApi;

namespace WpfApp1.Services
{
    public class AudioService
    {
        private WasapiLoopbackCapture? _loopbackCapture;
        private MemoryStream? _loopbackStream;
        private bool _isRecording;
        private readonly object _lock = new object();
        private DateTime _lastSoundTime = DateTime.Now;
        private DateTime _currentSpeechStart = DateTime.Now;
        private bool _hasActiveSpeech = false;

        // Событие, которое сработает, когда накопится звук
        public event Action<byte[]>? OnAudioChunkReady;

        public void StartRecording()
        {
            if (_isRecording) return;

            lock (_lock)
            {
                try
                {
                    // Захват системного звука (динамики / собеседник / Google переводчик)
                    _loopbackCapture = new WasapiLoopbackCapture();
                    _loopbackStream = new MemoryStream();

                    _loopbackCapture.DataAvailable += (sender, e) =>
                    {
                        lock (_lock)
                        {
                            if (_loopbackStream != null)
                            {
                                try
                                {
                                    // Пишем сырые PCM байты напрямую в стрим (без промежуточного WaveFileWriter!)
                                    _loopbackStream.Write(e.Buffer, 0, e.BytesRecorded);

                                    // VAD (Voice Activity Detection)
                                    if (_loopbackCapture.WaveFormat.Encoding == WaveFormatEncoding.IeeeFloat)
                                    {
                                        float max = 0;
                                        var buffer = new WaveBuffer(e.Buffer);
                                        for (int i = 0; i < e.BytesRecorded / 4; i++)
                                        {
                                            float sample = Math.Abs(buffer.FloatBuffer[i]);
                                            if (sample > max) max = sample;
                                        }
                                        if (max > 0.01f) // Порог громкости
                                        {
                                            _lastSoundTime = DateTime.Now;
                                            _hasActiveSpeech = true;
                                        }
                                    }
                                }
                                catch { }
                            }
                        }
                    };
                    _loopbackCapture.StartRecording();
                    _isRecording = true;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[AudioService] Ошибка запуска loopback-захвата: {ex.Message}");
                }
            }
        }
        public bool IsSilenceAndHasData(TimeSpan silenceThreshold, TimeSpan maxSpeechLength)
        {
            if (!_isRecording) return false;
            
            lock (_lock)
            {
                bool hasData = _loopbackStream != null && _loopbackStream.Length > 8000; // Примерно 0.25 секунды
                if (!hasData) 
                {
                    // Если нет данных, постоянно сдвигаем начало речи, чтобы таймер максимальной длины не сработал ложно
                    _currentSpeechStart = DateTime.Now;
                    return false;
                }

                if (!_hasActiveSpeech)
                {
                    // Если речи так и не было (одна тишина), очищаем буфер, если он стал слишком большим (например, больше 3 сек)
                    if (_loopbackStream != null && _loopbackStream.Length > 96000) 
                    {
                        _loopbackStream.SetLength(0);
                        _currentSpeechStart = DateTime.Now;
                        _lastSoundTime = DateTime.Now;
                    }
                    return false; // Речи нет, не нужно отправлять в Whisper
                }

                // Если молчит дольше порога
                bool isSilent = (DateTime.Now - _lastSoundTime) >= silenceThreshold;
                // Или если говорит без остановки дольше максимального времени
                bool isTooLong = (DateTime.Now - _currentSpeechStart) >= maxSpeechLength;

                return isSilent || isTooLong;
            }
        }

        public byte[]? ExtractAndResetAudio()
        {
            if (!_isRecording) return null;

            byte[] loopbackRaw = Array.Empty<byte>();
            WaveFormat? loopbackFormat = null;

            lock (_lock)
            {
                if (_loopbackStream != null && _loopbackCapture != null)
                {
                    try
                    {
                        loopbackFormat = _loopbackCapture.WaveFormat;
                        loopbackRaw = _loopbackStream.ToArray();
                        _loopbackStream.SetLength(0); // Сбрасываем буфер, но продолжаем запись!
                    }
                    catch { }
                }
            }

            if (loopbackRaw.Length == 0 || loopbackFormat == null) return null;

            // Как только мы извлекли данные, сбрасываем время начала следующей речи
            _currentSpeechStart = DateTime.Now;
            _lastSoundTime = DateTime.Now;
            _hasActiveSpeech = false;

            // Ресемплируем сырые байты в 16kHz Mono 16-bit PCM
            byte[] resampledPcm = ResampleTo16kHzMono16Bit(loopbackRaw, loopbackFormat);

            if (resampledPcm.Length > 4000)
            {
                // Проверяем с помощью нейросетевого WebRTC VAD, есть ли здесь реальная человеческая речь (игнорируем музыку и шум)
                if (!ContainsHumanSpeech(resampledPcm))
                {
                    return null;
                }

                try
                {
                    using var finalStream = new MemoryStream();
                    var targetFormat = new WaveFormat(16000, 16, 1);
                    using (var wavWriter = new WaveFileWriter(finalStream, targetFormat))
                    {
                        wavWriter.Write(resampledPcm, 0, resampledPcm.Length);
                    }
                    return finalStream.ToArray();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[AudioService] Ошибка создания WAV: {ex.Message}");
                }
            }
            return null;
        }

        private bool ContainsHumanSpeech(byte[] pcm16kHz)
        {
            try
            {
                using var vad = new WebRtcVadSharp.WebRtcVad() { OperatingMode = WebRtcVadSharp.OperatingMode.HighQuality };
                int frameSize = 960; // 30ms at 16kHz 16-bit mono
                int speechFrames = 0;
                
                for (int i = 0; i + frameSize <= pcm16kHz.Length; i += frameSize)
                {
                    var frame = new byte[frameSize];
                    Array.Copy(pcm16kHz, i, frame, 0, frameSize);
                    if (vad.HasSpeech(frame, WebRtcVadSharp.SampleRate.Is16kHz, WebRtcVadSharp.FrameLength.Is30ms))
                    {
                        speechFrames++;
                        // Если нашли хотя бы 2 кадра с речью (60 мс), считаем, что речь есть
                        if (speechFrames >= 2) return true;
                    }
                }
                return false;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AudioService] Ошибка VAD: {ex.Message}");
                return true; // Если VAD упал, на всякий случай пропускаем звук
            }
        }

        public void StopRecordingAndProcess()
        {
            if (!_isRecording) return;

            byte[] loopbackRaw = Array.Empty<byte>();
            WaveFormat? loopbackFormat = null;

            lock (_lock)
            {
                if (_loopbackStream != null && _loopbackCapture != null)
                {
                    try
                    {
                        loopbackFormat = _loopbackCapture.WaveFormat;
                        
                        // Получаем сырые байты и очищаем стрим для следующего интервала
                        loopbackRaw = _loopbackStream.ToArray();
                        _loopbackStream.SetLength(0);
                    }
                    catch { }
                }
            }

            if (loopbackRaw.Length == 0 || loopbackFormat == null) return;

            // Ресемплируем сырые байты в 16kHz Mono 16-bit PCM
            byte[] resampledPcm = ResampleTo16kHzMono16Bit(loopbackRaw, loopbackFormat);

            // Если накопилось достаточно звука (более 0.125 секунд = 4000 байт при 16kHz 16-bit Mono)
            if (resampledPcm.Length > 4000)
            {
                try
                {
                    // Создаем валидный WAV-файл с заголовком, так как Whisper.net требует заголовок WAV
                    using var finalStream = new MemoryStream();
                    var targetFormat = new WaveFormat(16000, 16, 1);
                    using (var wavWriter = new WaveFileWriter(finalStream, targetFormat))
                    {
                        wavWriter.Write(resampledPcm, 0, resampledPcm.Length);
                    }
                    
                    byte[] finalWav = finalStream.ToArray();
                    OnAudioChunkReady?.Invoke(finalWav);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[AudioService] Ошибка создания итогового WAV: {ex.Message}");
                }
            }
        }

        private byte[] ResampleTo16kHzMono16Bit(byte[] rawBytes, WaveFormat sourceFormat)
        {
            if (rawBytes == null || rawBytes.Length == 0) return Array.Empty<byte>();

            try
            {
                var targetFormat = new WaveFormat(16000, 16, 1);
                
                // Используем RawSourceWaveStream, так как в rawBytes находятся чистые сырые PCM данные
                using var memoryStream = new MemoryStream(rawBytes);
                using var sourceStream = new RawSourceWaveStream(memoryStream, sourceFormat);
                using var resampler = new MediaFoundationResampler(sourceStream, targetFormat);
                resampler.ResamplerQuality = 60;

                using var outStream = new MemoryStream();
                byte[] convertBuffer = new byte[8192];
                int read;
                while ((read = resampler.Read(convertBuffer, 0, convertBuffer.Length)) > 0)
                {
                    outStream.Write(convertBuffer, 0, read);
                }
                return outStream.ToArray();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AudioService] Ошибка ресемплирования: {ex.Message}");
                return Array.Empty<byte>();
            }
        }
    }
}