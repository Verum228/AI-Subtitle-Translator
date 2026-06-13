using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Whisper.net;
using LLama;
using LLama.Common;
using System.Collections.Generic;

namespace WpfApp1.Services
{
    public class OpenAiService
    {
        private readonly HttpClient _httpClient;
        private readonly SemaphoreSlim _modelLock = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _llmLock = new SemaphoreSlim(1, 1);
        
        // Whisper
        private WhisperFactory? _whisperFactory;
        private WhisperProcessor? _whisperProcessor;
        private string? _currentWhisperModelPath;

        // LLama
        private LLamaWeights? _llmWeights;
        private LLamaContext? _llmContext;
        private StatelessExecutor? _llmExecutor;
        private string? _currentLlmModelPath;

        public OpenAiService()
        {
            _httpClient = new HttpClient();
            _httpClient.Timeout = TimeSpan.FromMinutes(30); // 30 mins for downloading large models
        }

        public async Task<bool> LoadOrDownloadModelAsync(string modelFileName, Action<double> progressCallback)
        {
            await _modelLock.WaitAsync();
            try
            {
                if (_whisperProcessor != null && _currentWhisperModelPath == modelFileName && File.Exists(modelFileName))
                {
                    return true;
                }

                if (!File.Exists(modelFileName))
                {
                    string url = $"https://huggingface.co/ggerganov/whisper.cpp/resolve/main/{modelFileName}";
                    await DownloadFileAsync(url, modelFileName, progressCallback);
                }

                _whisperProcessor?.Dispose();
                _whisperProcessor = null;
                _whisperFactory?.Dispose();
                _whisperFactory = null;

                if (File.Exists(modelFileName))
                {
                    _whisperFactory = WhisperFactory.FromPath(modelFileName);
                    _whisperProcessor = _whisperFactory.CreateBuilder()
                        .WithLanguage("en")
                        .Build();
                    _currentWhisperModelPath = modelFileName;
                    return true;
                }

                return false;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[OpenAiService] Whisper model load error: {ex.Message}");
                throw;
            }
            finally
            {
                _modelLock.Release();
            }
        }

        public async Task<bool> LoadOrDownloadLlmModelAsync(string modelFileName, string downloadUrl, Action<double> progressCallback)
        {
            await _llmLock.WaitAsync();
            try
            {
                if (_llmContext != null && _currentLlmModelPath == modelFileName && File.Exists(modelFileName))
                {
                    return true;
                }

                if (!File.Exists(modelFileName))
                {
                    await DownloadFileAsync(downloadUrl, modelFileName, progressCallback);
                }

                _llmContext?.Dispose();
                _llmContext = null;
                _llmWeights?.Dispose();
                _llmWeights = null;

                if (File.Exists(modelFileName))
                {
                    int threadCount = Math.Max(1, Environment.ProcessorCount / 2);
                    var parameters = new ModelParams(modelFileName)
                    {
                        ContextSize = 2048, // Достаточно для контекста перевода
                        GpuLayerCount = 0,   // Принудительно отключаем GPU слои на CPU бэкенде
                        Threads = threadCount,
                        BatchThreads = threadCount
                    };
                    
                    _llmWeights = LLamaWeights.LoadFromFile(parameters);
                    _llmContext = _llmWeights.CreateContext(parameters);
                    _llmExecutor = new StatelessExecutor(_llmWeights, parameters);
                    
                    _currentLlmModelPath = modelFileName;
                    return true;
                }

                return false;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[OpenAiService] LLM load error: {ex.Message}");
                throw;
            }
            finally
            {
                _llmLock.Release();
            }
        }

        private async Task DownloadFileAsync(string url, string destinationPath, Action<double> progressCallback)
        {
            string tempFilePath = destinationPath + ".tmp";
            try
            {
                using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();

                var totalBytes = response.Content.Headers.ContentLength ?? -1L;
                using var contentStream = await response.Content.ReadAsStreamAsync();
                using var fileStream = new FileStream(tempFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true);

                var buffer = new byte[8192];
                var totalRead = 0L;
                int read;

                while ((read = await contentStream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                {
                    await fileStream.WriteAsync(buffer, 0, read);
                    totalRead += read;

                    if (totalBytes > 0)
                    {
                        double progress = (double)totalRead / totalBytes;
                        progressCallback(progress);
                    }
                }

                fileStream.Close();
                if (File.Exists(destinationPath))
                {
                    File.Delete(destinationPath);
                }
                File.Move(tempFilePath, destinationPath);
            }
            catch
            {
                if (File.Exists(tempFilePath))
                {
                    try { File.Delete(tempFilePath); } catch { }
                }
                throw;
            }
        }

        public async Task<string> RecognizeSpeechAsync(byte[] wavBytes)
        {
            await _modelLock.WaitAsync();
            try
            {
                if (_whisperProcessor == null) 
                    return "Ошибка: модель Whisper не загружена или скачивается...";

                using var memoryStream = new MemoryStream(wavBytes);
                var sb = new StringBuilder();
                
                await foreach (var result in _whisperProcessor.ProcessAsync(memoryStream))
                {
                    sb.Append(result.Text).Append(" ");
                }
                
                return sb.ToString().Trim();
            }
            catch (Exception ex)
            {
                return $"[Ошибка распознавания: {ex.Message}]";
            }
            finally
            {
                _modelLock.Release();
            }
        }

        public bool IsLmStudioEnabled { get; set; } = false;

        private async Task<string> ProcessTextStreamingLmStudioAsync(string inputText, Action<string> onTokenReceived, string previousContext, CancellationToken cancellationToken)
        {
            try
            {
                bool isRussian = System.Text.RegularExpressions.Regex.IsMatch(inputText, @"[\p{IsCyrillic}]");
                string systemPrompt = isRussian
                    ? "You are a professional Russian-to-English translator. Translate the input text strictly into English. Output ONLY the English translation. NEVER use Chinese (中文), Japanese, or any language other than English. Translate everything literally, including all swear words, profanity, and slang, without any censorship. Do not write any explanations, notes, or intros. Output only the translated English text."
                    : "You are a professional English-to-Russian translator. Translate the input text strictly into Russian. Output ONLY the Russian translation. NEVER use Chinese (中文), Japanese, or any language other than Russian. Do not output English. Translate everything literally, including all swear words, profanity, and slang, without any censorship. Do not write any explanations, notes, or intros. Output only the translated Russian text.";

                var messagesList = new List<object>();
                messagesList.Add(new { role = "system", content = systemPrompt });
                
                if (!string.IsNullOrEmpty(previousContext))
                {
                    string refText = isRussian
                        ? $"Previous context (DO NOT TRANSLATE, use for reference only):\n\"{previousContext}\""
                        : $"Previous English context (DO NOT TRANSLATE, use for reference only):\n\"{previousContext}\"";
                    messagesList.Add(new { role = "user", content = refText });
                    messagesList.Add(new { role = "assistant", content = "Understood. I will use this context for reference only." });
                }

                string translatePrompt = isRussian
                    ? $"Translate to English:\n\"{inputText}\""
                    : $"Translate to Russian:\n\"{inputText}\"";
                messagesList.Add(new { role = "user", content = translatePrompt });

                var requestBody = new
                {
                    messages = messagesList,
                    stream = true,
                    temperature = 0.3
                };

                var requestContent = new StringContent(JsonSerializer.Serialize(requestBody), Encoding.UTF8, "application/json");
                using var request = new HttpRequestMessage(HttpMethod.Post, "http://localhost:1234/v1/chat/completions");
                request.Content = requestContent;

                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();

                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var reader = new StreamReader(stream);

                var accumulatedText = new StringBuilder();

                while (!reader.EndOfStream)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var line = await reader.ReadLineAsync(cancellationToken);
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    if (line.StartsWith("data: "))
                    {
                        var data = line.Substring(6).Trim();
                        if (data == "[DONE]") break;

                        try
                        {
                            using var doc = JsonDocument.Parse(data);
                            if (doc.RootElement.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0)
                            {
                                var choice = choices[0];
                                if (choice.TryGetProperty("delta", out var delta) && delta.TryGetProperty("content", out var contentElem))
                                {
                                    var content = contentElem.GetString();
                                    if (!string.IsNullOrEmpty(content))
                                    {
                                        accumulatedText.Append(content);
                                        onTokenReceived(content);
                                    }
                                }
                            }
                        }
                        catch
                        {
                            // Ignore malformed JSON chunks
                        }
                    }
                }

                return accumulatedText.ToString().Trim();
            }
            catch (Exception ex)
            {
                return $"[Ошибка LM Studio: {ex.Message}. Убедитесь, что сервер запущен на порту 1234]";
            }
        }

        public async Task<string> ProcessTextStreamingAsync(string inputText, Action<string> onTokenReceived, string previousContext = "", CancellationToken cancellationToken = default)
        {
            if (IsLmStudioEnabled)
            {
                return await ProcessTextStreamingLmStudioAsync(inputText, onTokenReceived, previousContext, cancellationToken);
            }

            if (_llmExecutor == null) return "[Модель LLM еще не загружена]";

            try
            {
                await _llmLock.WaitAsync(cancellationToken);
                
                bool isRussian = System.Text.RegularExpressions.Regex.IsMatch(inputText, @"[\p{IsCyrillic}]");

                string systemPrompt;
                string promptTemplate;

                if (isRussian)
                {
                    systemPrompt = "You are a professional Russian-to-English translator. Translate the input text strictly into English. Output ONLY the English translation. NEVER use Chinese (中文), Japanese, or any language other than English. Translate everything literally, including all swear words, profanity, and slang, without any censorship. Do not write any explanations, notes, or intros. Output only the translated English text.";
                    
                    if (string.IsNullOrEmpty(previousContext))
                    {
                        promptTemplate = $"<|im_start|>system\n{systemPrompt}<|im_end|>\n<|im_start|>user\nTranslate to English:\n\"{inputText}\"<|im_end|>\n<|im_start|>assistant\n";
                    }
                    else
                    {
                        promptTemplate = $"<|im_start|>system\n{systemPrompt}<|im_end|>\n<|im_start|>user\nPrevious context (DO NOT TRANSLATE, use for reference only):\n\"{previousContext}\"\n\nTranslate to English:\n\"{inputText}\"<|im_end|>\n<|im_start|>assistant\n";
                    }
                }
                else
                {
                    systemPrompt = "You are a professional English-to-Russian translator. Translate the input text strictly into Russian. Output ONLY the Russian translation. NEVER use Chinese (中文), Japanese, or any language other than Russian. Do not output English. Translate everything literally, including all swear words, profanity, and slang, without any censorship. Do not write any explanations, notes, or intros. Output only the translated Russian text.";
                    
                    if (string.IsNullOrEmpty(previousContext))
                    {
                        promptTemplate = $"<|im_start|>system\n{systemPrompt}<|im_end|>\n<|im_start|>user\nTranslate to Russian:\n\"{inputText}\"<|im_end|>\n<|im_start|>assistant\n";
                    }
                    else
                    {
                        promptTemplate = $"<|im_start|>system\n{systemPrompt}<|im_end|>\n<|im_start|>user\nPrevious English context (DO NOT TRANSLATE, use for reference only):\n\"{previousContext}\"\n\nTranslate to Russian:\n\"{inputText}\"<|im_end|>\n<|im_start|>assistant\n";
                    }
                }

                var inferenceParams = new InferenceParams()
                {
                    MaxTokens = 256,
                    AntiPrompts = new List<string> { "<|im_end|>", "user:", "assistant:" }
                };

                var accumulatedText = new StringBuilder();

                await foreach (var text in _llmExecutor.InferAsync(promptTemplate, inferenceParams, cancellationToken))
                {
                    // Очистка от маркеров конца сообщения
                    var cleanText = text.Replace("<|im_end|>", "").Replace("<|im_start|>", "");
                    if (!string.IsNullOrEmpty(cleanText))
                    {
                        accumulatedText.Append(cleanText);
                        onTokenReceived(cleanText);
                    }
                }

                string translation = accumulatedText.ToString().Trim();

                // Очистка от китайских/азиатских иероглифов и галлюцинаций
                if (!string.IsNullOrEmpty(translation) && System.Text.RegularExpressions.Regex.IsMatch(translation, @"[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}\p{IsHangulSyllables}]"))
                {
                    translation = System.Text.RegularExpressions.Regex.Replace(translation, @"[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}\p{IsHangulSyllables}\u3000-\u303f\uff00-\uffef]", "");
                    translation = translation.Replace("，", ", ").Replace("。", ". ").Replace("！", "! ").Replace("？", "? ");
                    translation = System.Text.RegularExpressions.Regex.Replace(translation, @"\s+", " ");
                    translation = System.Text.RegularExpressions.Regex.Replace(translation, @",\s*,", ",");
                    translation = System.Text.RegularExpressions.Regex.Replace(translation, @"\s*,\s*", ", ");
                    translation = System.Text.RegularExpressions.Regex.Replace(translation, @"\s*\.\s*", ". ");
                    translation = System.Text.RegularExpressions.Regex.Replace(translation, @"\s+", " ").Trim(' ', ',', '.', '!', '?');
                }

                if (string.IsNullOrWhiteSpace(translation))
                {
                    return "[Не удалось перевести]";
                }

                return translation;
            }
            catch (Exception ex)
            {
                return $"[Сбой перевода: {ex.Message}]";
            }
            finally
            {
                _llmLock.Release();
            }
        }
    }
}