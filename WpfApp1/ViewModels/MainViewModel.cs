using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Threading;
using System.Text.RegularExpressions;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using WpfApp1.Models;
using WpfApp1.Services;

namespace WpfApp1.ViewModels
{
    public partial class MainViewModel : ObservableObject
    {
        private readonly AudioService _audioService;
        private readonly OpenAiService _openAiService;
        private readonly DispatcherTimer _loopTimer;
        private bool _isDownloading = false;
        private bool _isProcessingAudio = false;

        // Буфер накопления текста для перевода законченных предложений
        private string _transcriptionBuffer = "";
        private DateTime? _bufferStartTime = null;
        private DateTime _lastSpeechTime = DateTime.MinValue;
        private string _previousContext = "";

        [ObservableProperty]
        private SubtitleItem _currentSubtitle;

        [ObservableProperty]
        private string _status = "Слушаю собеседника...";

        [ObservableProperty]
        private bool _isLmStudioEnabled = false;

        private void LoadConfig()
        {
            try
            {
                if (System.IO.File.Exists("config.json"))
                {
                    string json = System.IO.File.ReadAllText("config.json");
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("IsLmStudioEnabled", out var prop))
                    {
                        IsLmStudioEnabled = prop.GetBoolean();
                        _openAiService.IsLmStudioEnabled = IsLmStudioEnabled;
                    }
                }
            }
            catch { }
        }

        private void SaveConfig()
        {
            try
            {
                var data = new { IsLmStudioEnabled = IsLmStudioEnabled };
                string json = JsonSerializer.Serialize(data);
                System.IO.File.WriteAllText("config.json", json);
            }
            catch { }
        }

        async partial void OnIsLmStudioEnabledChanged(bool value)
        {
            _openAiService.IsLmStudioEnabled = value;
            SaveConfig();
            
            if (!value)
            {
                // Если отключили LM Studio, нужно убедиться, что локальная модель загружена
                await Task.Run(async () =>
                {
                    try
                    {
                        Status = "Подготовка локальной языковой модели...";
                        string llmModel = "qwen2.5-1.5b-instruct-q4_k_m.gguf";
                        string llmUrl = "https://huggingface.co/Qwen/Qwen2.5-1.5B-Instruct-GGUF/resolve/main/qwen2.5-1.5b-instruct-q4_k_m.gguf";
                        bool success = await _openAiService.LoadOrDownloadLlmModelAsync(llmModel, llmUrl, (progress) =>
                        {
                            Status = $"Скачивание языковой модели: {(progress * 100):F0}%";
                        });
                        if (success)
                        {
                            Status = "Локальная модель готова. Слушаю собеседника...";
                        }
                        else
                        {
                            Status = "Сбой загрузки локальной модели.";
                        }
                    }
                    catch (Exception ex)
                    {
                        Status = $"Ошибка при загрузке модели: {ex.Message}";
                    }
                });
            }
            else
            {
                Status = "LM Studio активна. Слушаю собеседника...";
            }
        }

        public MainViewModel()
        {
            _audioService = new AudioService();
            _openAiService = new OpenAiService();
            
            LoadConfig();

            _currentSubtitle = new SubtitleItem
            {
                Original = "Play some English audio to start...",
                Translation = "Воспроизведите аудио на английском для перевода..."
            };

            _audioService.OnAudioChunkReady += async (wavBytes) => await ProcessAudioAsync(wavBytes);
            _audioService.StartRecording();

            _loopTimer = new DispatcherTimer();
            _loopTimer.Interval = TimeSpan.FromMilliseconds(300);
            _loopTimer.Tick += async (s, e) =>
            {
                if (_isDownloading || _isProcessingAudio) return;

                // Проверяем, молчит ли собеседник 1 секунду ИЛИ говорит без остановки 3.0 секунды
                if (_audioService.IsSilenceAndHasData(TimeSpan.FromSeconds(0.7), TimeSpan.FromSeconds(3.0)))
                {
                    var wavBytes = _audioService.ExtractAndResetAudio();
                    if (wavBytes != null)
                    {
                        await ProcessAudioAsync(wavBytes);
                    }
                }
            };
            _loopTimer.Start();

            // Принудительно запускаем инициализацию базовой модели
            _ = InitializeModelAsync();
        }

        private async Task InitializeModelAsync()
        {
            if (_isDownloading) return;
            _isDownloading = true;

            string whisperModel = "ggml-base.en.bin";
            string llmModel = "qwen2.5-1.5b-instruct-q4_k_m.gguf";
            string llmUrl = "https://huggingface.co/Qwen/Qwen2.5-1.5B-Instruct-GGUF/resolve/main/qwen2.5-1.5b-instruct-q4_k_m.gguf";

            try
            {
                Status = "Подготовка аудио модели (Whisper)...";

                bool whisperSuccess = await _openAiService.LoadOrDownloadModelAsync(whisperModel, (progress) =>
                {
                    Status = $"Скачивание аудио модели: {(progress * 100):F0}%";
                });

                if (!whisperSuccess)
                {
                    Status = "Сбой загрузки аудио модели.";
                    return;
                }

                if (IsLmStudioEnabled)
                {
                    Status = "LM Studio активна. Слушаю собеседника...";
                    return;
                }

                Status = "Подготовка языковой модели (LLM)...";

                bool llmSuccess = await _openAiService.LoadOrDownloadLlmModelAsync(llmModel, llmUrl, (progress) =>
                {
                    Status = $"Скачивание языковой модели: {(progress * 100):F0}%";
                });

                if (llmSuccess)
                {
                    Status = "Все модели готовы. Слушаю собеседника...";
                }
                else
                {
                    Status = "Сбой загрузки языковой модели.";
                }
            }
            catch (Exception ex)
            {
                Status = $"Ошибка при загрузке модели: {ex.Message}";
            }
            finally
            {
                _isDownloading = false;
            }
        }

        // Этот метод решает ошибку CS1061 в MainWindow.xaml.cs!
        public async Task ProcessTextManualAsync(string englishText)
        {
            if (_isDownloading)
            {
                Status = "Подождите, скачивается модель Whisper...";
                return;
            }

            if (_isProcessingAudio) return;
            _isProcessingAudio = true;

            try
            {
                Status = "Перевожу...";

                // Сбрасываем буфер голосового перевода при ручном вводе
                _transcriptionBuffer = "";
                _bufferStartTime = null;
                _previousContext = "";

                var subtitle = new SubtitleItem
                {
                    Original = englishText,
                    Translation = ""
                };
                CurrentSubtitle = subtitle;

                var accumulated = "";
                var translation = await _openAiService.ProcessTextStreamingAsync(englishText, token =>
                {
                    accumulated += token;
                    _ = System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
                    {
                        subtitle.Translation = accumulated;
                    });
                });

                _ = System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
                {
                    subtitle.Translation = translation;
                });

                Status = "Готово! Слушаю собеседника...";
            }
            catch (Exception ex)
            {
                Status = $"Ошибка перевода: {ex.Message}";
            }
            finally
            {
                _isProcessingAudio = false;
            }
        }

        private async Task ProcessAudioAsync(byte[] wavBytes)
        {
            if (_isDownloading || _isProcessingAudio) return;
            _isProcessingAudio = true;

            try
            {
                Status = "Распознаю речь (Whisper)...";

                string englishText = await _openAiService.RecognizeSpeechAsync(wavBytes);

                if (string.IsNullOrWhiteSpace(englishText))
                {
                    Status = "Слушаю собеседника...";
                    return;
                }

                if (englishText.Contains("[Ошибка"))
                {
                    Status = englishText; // Отображаем ошибку напрямую в интерфейсе
                    return;
                }

                // Убираем все фоновые маркеры Whisper: [music], (laughter), *sigh*, ♪ music ♪
                englishText = Regex.Replace(englishText, @"\[.*?\]|\(.*?\)|(?:\*|♪).*?(?:\*|♪)", "").Trim();

                if (string.IsNullOrWhiteSpace(englishText))
                {
                    Status = "Слушаю собеседника...";
                    return;
                }

                // Если текст содержит китайские иероглифы, японскую кану, кириллицу, корейский или арабский (явные галлюцинации Whisper), игнорируем
                if (Regex.IsMatch(englishText, @"[\p{IsCJKUnifiedIdeographs}\p{IsCyrillic}\p{IsHiragana}\p{IsKatakana}\p{IsHangulSyllables}\p{IsArabic}]"))
                {
                    Status = "Слушаю собеседника...";
                    return;
                }

                // Фильтруем частые галлюцинации Whisper на пустом шуме
                var lower = englishText.ToLower();
                if (lower == "you" || lower == "you." || lower == "thank you" || lower == "thank you." || lower == "thanks" || lower == "thanks." || lower == "you..." || lower == "thank you...")
                {
                    Status = "Слушаю собеседника...";
                    return;
                }

                var now = DateTime.UtcNow;

                // Если была долгая пауза, или буфер слишком разросся по длине/времени, сбрасываем его
                if (!string.IsNullOrEmpty(_transcriptionBuffer))
                {
                    bool tooLongPause = (now - _lastSpeechTime).TotalSeconds > 2.5;
                    bool tooMuchText = _transcriptionBuffer.Length > 150;
                    bool tooMuchTime = _bufferStartTime.HasValue && (now - _bufferStartTime.Value).TotalSeconds > 10.0;

                    if (tooLongPause || tooMuchText || tooMuchTime)
                    {
                        _previousContext = _transcriptionBuffer;
                        _transcriptionBuffer = "";
                        _bufferStartTime = null;
                    }
                }

                _lastSpeechTime = now;

                // Накапливаем текст
                if (string.IsNullOrEmpty(_transcriptionBuffer))
                {
                    _transcriptionBuffer = englishText;
                    _bufferStartTime = now;
                }
                else
                {
                    _transcriptionBuffer = _transcriptionBuffer.Trim() + " " + englishText;
                }

                Status = "Перевожу (GPT)...";

                var subtitle = new SubtitleItem
                {
                    Original = _transcriptionBuffer,
                    Translation = ""
                };
                CurrentSubtitle = subtitle;

                var accumulated = "";
                var translation = await _openAiService.ProcessTextStreamingAsync(_transcriptionBuffer, token =>
                {
                    accumulated += token;
                    _ = System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
                    {
                        subtitle.Translation = accumulated;
                    });
                }, _previousContext);

                _ = System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
                {
                    subtitle.Translation = translation;
                });

                // Если текущий накопленный буфер заканчивается на знак препинания (.!?), то следующая фраза начнет новый буфер
                string trimmedBuffer = _transcriptionBuffer.Trim();
                if (Regex.IsMatch(trimmedBuffer, @"[.!?]""?$"))
                {
                    _previousContext = _transcriptionBuffer;
                    _transcriptionBuffer = "";
                    _bufferStartTime = null;
                }

                Status = "Слушаю собеседника...";
            }
            catch (Exception ex)
            {
                Status = $"Ошибка перевода: {ex.Message}";
            }
            finally
            {
                _isProcessingAudio = false;
            }
        }
    }
}