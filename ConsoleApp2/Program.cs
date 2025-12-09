using NAudio.Wave;
using Newtonsoft.Json;
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Speech.Synthesis;
using System.Threading;
using System.Threading.Tasks;
using Vosk;

namespace VoiceAssistant
{
    internal static class Program
    {
        // Настройки
        private const string ModelFolderName = "model"; // Папка с моделью рядом с .exe
        private const string ModelDownloadUrl = "https://alphacephei.com/vosk/models/vosk-model-small-ru-0.22.zip";
        private const int SampleRate = 16000;
        private const int BufferSize = 81920; // для скачивания и копирования

        // Компоненты
        private static Model? _model;
        private static VoskRecognizer? _recognizer;
        private static WaveInEvent? _waveIn;
        private static SpeechSynthesizer? _synth;
        private static volatile bool _isSpeaking = false;
        private static ManualResetEventSlim _exitEvent = new ManualResetEventSlim(false);
        private static volatile bool _exitAfterSpeak = false;

        static async Task<int> Main(string[] args)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Console.WriteLine("=== Голосовой помощник (Vosk auto-install) ===");
            Console.WriteLine();

            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var modelFolder = Path.Combine(baseDir, ModelFolderName);
                   
            
            if (!InitializeVosk(modelFolder))
            {
                Console.WriteLine("Не удалось инициализировать Vosk. Проверьте архитектуру (x64/x86), наличие libvosk.dll и согласованность платформы.");
                return 1;
            }

            
            InitializeTTS();

          
            if (!InitializeMicrophone())
            {
                Console.WriteLine("Не удалось инициализировать микрофон. Перейдём в текстовый режим.");
                RunTextMode();
                return 0;
            }

            ShowHelp();

            Console.CancelKeyPress += (s, e) =>
            {
                e.Cancel = true;
                Console.WriteLine("\nЗавершение работы...");
                _exitEvent.Set();
            };

           
            _exitEvent.Wait();

           
            if (_exitAfterSpeak)
            {
                while (_isSpeaking) Thread.Sleep(100);
            }

            Cleanup();
            Console.WriteLine("Завершено.");
            return 0;
        }

        private static bool IsModelPresent(string modelFolder)
        {
            try
            {
                if (!Directory.Exists(modelFolder)) return false;

                
                var files = Directory.GetFiles(modelFolder, "*", SearchOption.AllDirectories);
                if (files.Length == 0) return false;

                
                var hasAm = Directory.GetDirectories(modelFolder, "am", SearchOption.AllDirectories).Any();
                var hasMdl = files.Any(f => f.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase));
                var hasConf = files.Any(f => Path.GetFileName(f).StartsWith("conf", StringComparison.OrdinalIgnoreCase));

                return hasAm || hasMdl || hasConf;
            }
            catch
            {
                return false;
            }
        }

        private static async Task DownloadAndInstallModelAsync(string url, string modelFolder, CancellationToken cancellationToken)
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "vosk_install_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            var tempZip = Path.Combine(tempDir, "model.zip");

            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };

            using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
            {
                response.EnsureSuccessStatusCode();

                var total = response.Content.Headers.ContentLength ?? -1L;
                using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var fileStream = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);

                Console.WriteLine("Начинаю скачивание модели...");
                var buffer = new byte[BufferSize];
                long totalRead = 0;
                int read;
                var lastReport = DateTime.MinValue;

                while ((read = await contentStream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
                {
                    await fileStream.WriteAsync(buffer, 0, read, cancellationToken);
                    totalRead += read;

                    if ((DateTime.Now - lastReport).TotalMilliseconds > 300 || totalRead == total)
                    {
                        lastReport = DateTime.Now;
                        if (total > 0)
                        {
                            var perc = Math.Round(totalRead * 100.0 / total, 1);
                            Console.Write($"\rСкачано {FormatBytes(totalRead)} / {FormatBytes(total)} ({perc}%)   ");
                        }
                        else
                        {
                            Console.Write($"\rСкачано {FormatBytes(totalRead)}   ");
                        }
                    }
                }
                Console.WriteLine("\nСкачивание завершено.");
            }

            Console.WriteLine("Распаковка архива...");
            ZipFile.ExtractToDirectory(tempZip, tempDir);

            
            var extractedDirs = Directory.GetDirectories(tempDir).Where(d => d != tempZip).ToArray();
            string foundModelDir = extractedDirs.FirstOrDefault(d =>
                Directory.GetFiles(d, "*", SearchOption.AllDirectories).Length > 10) 
                ?? extractedDirs.FirstOrDefault() ?? tempDir;

            
            CopyAllFiles(foundModelDir, modelFolder);

            
            try
            {
                if (File.Exists(tempZip)) File.Delete(tempZip);
                Directory.Delete(tempDir, true);
            }
            catch { }

            
            if (!IsModelPresent(modelFolder))
            {
                throw new InvalidOperationException("После установки модель не обнаружена или повреждена.");
            }

            Console.WriteLine("Модель установлена успешно: " + modelFolder);
        }

        private static void CopyAllFiles(string sourceDir, string targetDir)
        {
            if (!Directory.Exists(targetDir)) Directory.CreateDirectory(targetDir);

            foreach (var dir in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(sourceDir, dir);
                var dest = Path.Combine(targetDir, relative);
                if (!Directory.Exists(dest)) Directory.CreateDirectory(dest);
            }

            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(sourceDir, file);
                var dest = Path.Combine(targetDir, relative);
                var destDir = Path.GetDirectoryName(dest);
                if (!Directory.Exists(destDir)) Directory.CreateDirectory(destDir);
                File.Copy(file, dest, overwrite: true);
            }
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("F1") + " KB";
            return (bytes / (1024.0 * 1024.0)).ToString("F2") + " MB";
        }

        private static bool InitializeVosk(string modelFolder)
        {
            try
            {
                Console.WriteLine("Инициализация Vosk...");

                Vosk.Vosk.SetLogLevel(0);

                
                _model = new Model(modelFolder);

                
                _recognizer = new VoskRecognizer(_model, SampleRate);
                try
                {
                    _recognizer.SetWords(true);
                }
                catch { /* не критично */ }

                Console.WriteLine("Vosk готов.");
                return true;
            }
            catch (AccessViolationException av)
            {
                Console.WriteLine("AccessViolationException при инициализации Vosk: " + av.Message);
                Console.WriteLine("Причины: несоответствие архитектуры (x86/x64) или повреждение native-библиотеки libvosk.dll.");
                Console.WriteLine("Проверьте, что проект собирается для x64 (если у вас 64-битная ОС) и что пакет Vosk корректно установлен.");
                return false;
            }
            catch (BadImageFormatException bf)
            {
                Console.WriteLine("BadImageFormatException: " + bf.Message);
                Console.WriteLine("Скорее всего неверная разрядность сборки/библиотеки.");
                return false;
            }
            catch (Exception ex)
            {
                Console.WriteLine("Ошибка инициализации Vosk: " + ex.Message);
                return false;
            }
        }

        private static void InitializeTTS()
        {
            try
            {
                _synth = new SpeechSynthesizer();
                _synth.SetOutputToDefaultAudioDevice();
                _synth.Volume = 100;
                _synth.Rate = 0;

                var russian = _synth.GetInstalledVoices()
                    .Where(v => v.Enabled && v.VoiceInfo.Culture.Name.StartsWith("ru", StringComparison.OrdinalIgnoreCase))
                    .Select(v => v.VoiceInfo)
                    .FirstOrDefault();

                if (russian != null)
                {
                    _synth.SelectVoice(russian.Name);
                    Console.WriteLine($"TTS: выбран голос {russian.Name}");
                }
                else
                {
                    var any = _synth.GetInstalledVoices().FirstOrDefault();
                    if (any != null) _synth.SelectVoice(any.VoiceInfo.Name);
                    Console.WriteLine("TTS: выбран дефолтный голос (русский не найден).");
                }

                _synth.SpeakCompleted += (s, e) =>
                {
                    _isSpeaking = false;
                    if (_exitAfterSpeak)
                        _exitEvent.Set();
                };
            }
            catch (Exception ex)
            {
                Console.WriteLine("Ошибка инициализации TTS: " + ex.Message);
            }
        }

        private static bool InitializeMicrophone()
        {
            try
            {
                var deviceCount = WaveInEvent.DeviceCount;
                Console.WriteLine($"Найдено аудио устройств: {deviceCount}");
                if (deviceCount == 0)
                {
                    Console.WriteLine("Аудиоустройство не найдено.");
                    return false;
                }

                for (int i = 0; i < deviceCount; i++)
                {
                    var caps = WaveInEvent.GetCapabilities(i);
                    Console.WriteLine($"[{i}] {caps.ProductName}");
                }

                _waveIn = new WaveInEvent
                {
                    DeviceNumber = 0,
                    WaveFormat = new WaveFormat(SampleRate, 16, 1),
                    BufferMilliseconds = 100
                };

                _waveIn.DataAvailable += WaveIn_DataAvailable;
                _waveIn.RecordingStopped += (s, e) => Console.WriteLine("Микрофон: запись остановлена.");

                _waveIn.StartRecording();
                Console.WriteLine("Микрофон включен и идет захват аудио.");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine("Ошибка инициализации микрофона: " + ex.Message);
                return false;
            }
        }

        private static void WaveIn_DataAvailable(object? sender, WaveInEventArgs e)
        {
            if (_isSpeaking) return; 

            try
            {
                if (_recognizer == null) return;

                
                if (_recognizer.AcceptWaveform(e.Buffer, e.BytesRecorded))
                {
                    var json = _recognizer.Result();
                    var r = JsonConvert.DeserializeObject<VoskResult>(json);
                    if (r != null && !string.IsNullOrWhiteSpace(r.text))
                    {
                        Console.WriteLine($"\n🎤 Распознано: {r.text}");
                        ProcessCommand(r.text);
                    }
                }
                else
                {
                  
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Ошибка обработки аудио: " + ex.Message);
            }
        }

        private static void ProcessCommand(string command)
        {
            var text = command.ToLowerInvariant();
            string response;

            if (text.Contains("привет") || text.Contains("здравствуй"))
            {
                response = "Привет! Рад помочь.";
            }
            else if (text.Contains("как дела"))
            {
                response = "Спасибо, хорошо! А у вас?";
            }
            else if (text.Contains("хорошо"))
            {
                response = "Хорошо когда всё хорошо";
            }
            else if (text.Contains("кто си шарп учил"))
            {
                response = "Точно не я";
            }
            else if (text.Contains("плохо"))
            {
                response = "плохо когда всё плохо";
            }
            else if (text.Contains("кто мой любимый преподаватель"))
            {
                response = "конечно же Касылкасова Камила Нуралиевна!";
            }
            else if (text.Contains("время") || text.Contains("сколько времени"))
            {
                response = $"Сейчас {DateTime.Now:HH:mm}";
            }
            else if (text.Contains("дата") || text.Contains("какое сегодня число"))
            {
                response = $"Сегодня {DateTime.Now:dd MMMM yyyy} года";
            }
            else if (text.Contains("выход") || text.Contains("стоп") || text.Contains("закрой") || text.Contains("туши свет"))
            {
                {
                    response = "До свидания!";
                    _exitAfterSpeak = true;
                }
            }
            else if (text.Contains("открой youtube") || text.Contains("открой ютуб"))
            {
                OpenBrowser("https://youtube.com");
                response = "Открываю YouTube";
            }
            else if (text.Contains("открой браузер") || text.Contains("открой интернет") ||
                     text.Contains("открой google") || text.Contains("открой гугл"))
            {
                OpenBrowser("https://google.com");
                response = "Открываю Google";
            }
            else if (text.Contains("расскажи шутку") || text.Contains("пошути"))
            {
                var jokes = new[]
                {
                    "Чем гуще лес, if else if else",
                    "Чем гуще лес, if else if else",
                    "Почему программисты так плохо готовят? Они постоянно путают печенье с куки!",
                    "Что говорит один байт другому байту? Я тебя бить буду!",
                    "Зачем программисту очки? Чтобы лучше видеть код!"
                };
                response = jokes[new Random().Next(jokes.Length)];
            }
            else if (text.Contains("помощь") || text.Contains("что ты умеешь"))
            {
                ShowHelp();
                response = "Вот список моих команд. Чем еще могу помочь?";
            }
            else
            {
                OpenSearchInBrowser(command);
                response = "Открываю поиск в Google.";
            }

            Console.WriteLine($"🤖: {response}");
            Speak(response);
        }

        private static void OpenBrowser(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ Не удалось открыть браузер: {ex.Message}");
            }
        }

        private static void OpenSearchInBrowser(string query)
        {
            try
            {
                var searchUrl = "https://www.google.ru/search?q=" + Uri.EscapeDataString(query) + "&hl=ru&gl=ru&lr=lang_ru";
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    Process.Start(new ProcessStartInfo(searchUrl) { UseShellExecute = true });
                }
                else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                {
                    Process.Start("xdg-open", searchUrl);
                }
                else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                {
                    Process.Start("open", searchUrl);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Failed to open browser search: " + ex.Message);
            }
        }

        private static void Speak(string text)
        {
            if (_synth == null) return;
            if (_isSpeaking) return;

            _isSpeaking = true;
            try
            {
                _synth.SpeakAsync(text);
            }
            catch (Exception ex)
            {
                Console.WriteLine("Ошибка TTS: " + ex.Message);
                _isSpeaking = false;
            }
        }

        private static void ShowHelp()
        {
            Console.WriteLine("\nГоворите команды: привет, как дела, хорошо, время, дата, пошути, помощь, найди [запрос], запрос в гугл, выход");
            Console.WriteLine("Ctrl+C — выйти\n");
        }

        private static void RunTextMode()
        {
            Console.WriteLine("Текстовый режим. Введите команды (выход — для выхода).");
            while (true)
            {
                Console.Write("> ");
                var line = Console.ReadLine()?.Trim() ?? "";
                if (string.IsNullOrEmpty(line)) continue;
                ProcessCommand(line);
                if (_exitAfterSpeak) break;
            }
        }

        private static void Cleanup()
        {
            try { _waveIn?.StopRecording(); } catch { }
            try { _waveIn?.Dispose(); } catch { }
            try { _recognizer?.Dispose(); } catch { }
            try { _model?.Dispose(); } catch { }
            try { _synth?.Dispose(); } catch { }
        }
    }

   
    public class VoskResult
    {
        [JsonProperty("text")]
        public string text { get; set; } = "";

        [JsonProperty("result")]
        public VoskWord[]? result { get; set; }
    }

    public class VoskWord
    {
        [JsonProperty("conf")]
        public double conf { get; set; }

        [JsonProperty("start")]
        public double start { get; set; }

        [JsonProperty("end")]
        public double end { get; set; }

        [JsonProperty("word")]
        public string? word { get; set; }
    }
}
