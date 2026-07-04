using Newtonsoft.Json;
using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Windows;

namespace OsEngine.Logging
{
    public class ServerTelegram
    {
        private static ServerTelegram _server;

        private readonly HttpClient _httpClient;

        /// <summary>
        /// Last message Update Id
        /// -  ID последнего сообщения
        /// </summary>
        private long _lastUpdateId;

        /// <summary>
        /// Bot Token
        /// - Токен бота
        /// </summary>
        public string BotToken;

        /// <summary>
        /// Chat Id
        /// - ID чата
        /// </summary>
        public long ChatId;

        /// <summary>
        /// Processing Command from Telegram
        /// - Разрешение на обработку команд
        /// </summary>
        public bool ProcessingCommand;

        /// <summary>
        /// Shows whether the server is ready to work
        /// - Готов ли сервер к работе
        /// </summary>
        private static bool _isReady;

        /// <summary>
        /// Queue of messages
        /// - Очередь сообщений
        /// </summary>
        private ConcurrentQueue<(string, LogMessage)> _messagesQueue = new ConcurrentQueue<(string, LogMessage)>();

        public static ServerTelegram GetServer()
        {
            if (_server == null)
            {
                _server = new ServerTelegram();
            }
            return _server;
        }

        //constructor - конструктор

        private ServerTelegram()
        {
            Load();

            _httpClient = new HttpClient();

            //message queue parsing thread - поток разбора очереди сообщений
            Thread worker1 = new Thread(PullMessages);
            worker1.CurrentCulture = new CultureInfo("ru-RU");
            worker1.IsBackground = true;
            worker1.Start();

            //the stream of receiving commands and messages from Telegram - поток получения команд и сообщений из Телеграм
            Thread worker2 = new Thread(PollAndHandleUpdatesAsync);
            worker2.CurrentCulture = new CultureInfo("ru-RU");
            worker2.IsBackground = true;
            worker2.Start();
        }

        private const int MaxRetries = 3;
        private const int MinSendIntervalMs = 1100;

        private DateTime _lastSendTime = DateTime.MinValue;

        /// <summary>
        /// Send message to telegram with retry on rate-limit (429) and per-message throttle.
        /// </summary>
        private void SendMessageAsync(string messageText)
        {
            try
            {
                TimeSpan elapsed = DateTime.UtcNow - _lastSendTime;
                if (elapsed.TotalMilliseconds < MinSendIntervalMs)
                {
                    Thread.Sleep(MinSendIntervalMs - (int)elapsed.TotalMilliseconds);
                }

                string replyKeyboardJson = $@"
                    {{""keyboard"": 
                    [
                        [{{""text"": ""StopAllBots""}}, {{""text"": ""StartAllBots""}}],
                        [{{""text"": ""CancelAllActiveOrders""}}, {{""text"": ""GetStatus""}}]
                    ],
                    ""resize_keyboard"": true
                    }}";

                if (!ProcessingCommand)
                {
                    replyKeyboardJson = @"{""keyboard"": [[]]}";
                }

                messageText = CheckString(messageText);
                string requestUrl = $"https://api.telegram.org/bot{BotToken}/sendMessage?chat_id={ChatId}" +
                                    $"&text={Uri.EscapeDataString(messageText)}" +
                                    $"&parse_mode=MarkdownV2" +
                                    $"&reply_markup={Uri.EscapeDataString(replyKeyboardJson)}";

                for (int attempt = 0; attempt <= MaxRetries; attempt++)
                {
                    HttpResponseMessage response = _httpClient.GetAsync(requestUrl).Result;
                    _lastSendTime = DateTime.UtcNow;

                    if (response.IsSuccessStatusCode)
                    {
                        _ = response.Content.ReadAsStringAsync().Result;
                        return;
                    }

                    if (response.StatusCode == (HttpStatusCode)429)
                    {
                        int retryAfterSec = 5;
                        if (response.Headers.RetryAfter?.Delta != null)
                        {
                            retryAfterSec = (int)response.Headers.RetryAfter.Delta.Value.TotalSeconds + 1;
                        }

                        Thread.Sleep(retryAfterSec * 1000);
                        continue;
                    }

                    _ = response.Content.ReadAsStringAsync().Result;
                    return;
                }
            }
            catch
            {
                // network failures must not crash the trading process
            }
        }

        /// <summary>
        /// Poll and handle updates (commands).
        /// Skips polling when ProcessingCommand is disabled to reduce API load.
        /// </summary>
        private void PollAndHandleUpdatesAsync()
        {
            while (true)
            {
                if (MainWindow.ProccesIsWorked == false)
                {
                    return;
                }

                if (!ProcessingCommand)
                {
                    Thread.Sleep(5000);
                    continue;
                }

                try
                {
                    HttpResponseMessage response = _httpClient.GetAsync($"https://api.telegram.org/bot{BotToken}/getUpdates" +
                                                                        $"?offset={_lastUpdateId + 1}" +
                                                                        $"&timeout=10" +
                                                                        $"&allowed_updates=[\"message\"]").Result;
                
                    string responseContent = response.Content.ReadAsStringAsync().Result;
                
                    Response updates = JsonConvert.DeserializeAnonymousType(responseContent, new Response());
                
                    if (updates.result == null)
                    {
                        continue;
                    }

                    for (int i = 0; i < updates.result.Length; i++)
                    {
                        if(updates.result[i].message != null)
                        {
                            HandleCallbackQuery(updates.result[i].message);
                        }
                    
                        _lastUpdateId = updates.result[i].update_id;
                    }
                }
                catch
                {
                    Thread.Sleep(2000);
                }
            }
        }

        /// <summary>
        /// command handler
        /// - обработчик команд
        /// </summary>
        /// <param name="msg"></param>
        private void HandleCallbackQuery(Message msg)
        {
            if (msg == null)
            {
                return;
            }

            if (!ProcessingCommand)
            {
                return;
            }
            
            switch (msg.text)
            {
                case "StopAllBots":
                    ExecuteCommand(null, Command.StopAllBots);
                    break;
                case "StartAllBots":
                    ExecuteCommand(null, Command.StartAllBots);
                    break;
                case "CancelAllActiveOrders":
                    ExecuteCommand(null, Command.CancelAllActiveOrders);
                    break;
                case "GetStatus":
                    ExecuteCommand(null, Command.GetStatus);
                    break;
            }
        }

        /// <summary>
        /// message queue handling
        /// - обработка очереди сообщений
        /// </summary>
        private void PullMessages()
        {
            Thread.Sleep(500);
            
            while (true)
            {
                try
                {
                    if(MainWindow.ProccesIsWorked == false)
                    {
                        return;
                    }

                    if (_messagesQueue == null)
                    {
                        Thread.Sleep(1000);
                        continue;
                    }
                    if (_messagesQueue.Count == 0)
                    {
                        Thread.Sleep(1000);
                        continue;
                    }
                    if (!_isReady)
                    {
                        Thread.Sleep(2000);
                        continue;
                    }

                    if(!_messagesQueue.TryDequeue(out (string, LogMessage) msg)) 
                        continue;

                    if (msg.Item2.Type == LogMessageType.Error)
                    {
                        msg.Item2.Message = "__" + msg.Item2.Message + "__";
                    }

                    SendMessageAsync($"{msg.Item1} | {msg.Item2.Message}");

                    if (_messagesQueue.Count > 20)
                    {
                        Thread.Sleep(200);
                    }
                }
                catch
                {
                    Thread.Sleep(2000);
                }
            }
        }

        /// <summary>
        /// Create command event
        /// - Создание события c командой
        /// </summary>
        /// <param name="botName"></param>
        /// <param name="cmd"></param>
        public void ExecuteCommand(string botName, Command cmd)
        {
            try
            {
                TelegramCommandEvent?.Invoke(botName, cmd);
            }
            catch(Exception ex) 
            {
                MessageBox.Show(ex.ToString());
            }
        }

        public event Action<string, Command> TelegramCommandEvent;

        /// <summary>
        /// Checking the message string for valid characters
        /// - проверка строки сообщения на валидные символы
        /// </summary>
        /// <param name="str"></param>
        /// <returns></returns>
        string CheckString(string str)
        {
            Char[] symbols = str.ToCharArray();
            string newStr = "";
            for (int i = 0; i < symbols.Length; i++)
            {
                if (symbols[i] == '_' || symbols[i] == '*' || symbols[i] == '[' || symbols[i] == ']' || symbols[i] == '('
                    || symbols[i] == ')' || symbols[i] == '`' || symbols[i] == '~' || symbols[i] == '>' || symbols[i] == '#'
                    || symbols[i] == '+' || symbols[i] == '-' || symbols[i] == '=' || symbols[i] == '|'
                    || symbols[i] == '{' || symbols[i] == '}' || symbols[i] == '.' || symbols[i] == '!'
                    || symbols[i] == '\\') 
                {
                    newStr += "\\" + symbols[i];
                }
                else
                {
                    newStr += symbols[i];
                }
            }
            return newStr;
        }

        /// <summary>
        /// Send message to telegram server
        /// - Отправка сообщения в сервер телеграм
        /// </summary>
        /// <param name="nameBot"></param>
        /// <param name="message"></param>
        public void Send(LogMessage message, string nameBot)
        {
            if (!_isReady)
            {
                return;
            }
            
            _messagesQueue.Enqueue((nameBot, message));
        }

        /// <summary>
        /// Read initial data
        /// - Загрузить установочные данные
        /// </summary>
        public void Load()
        {
            try
            {
                if (File.Exists(@"Engine\telegramSet.txt"))
                {
                    using StreamReader reader = new StreamReader(@"Engine\telegramSet.txt");
                    BotToken = reader.ReadLine();
                    ChatId = Convert.ToInt64(reader.ReadLine());
                    string isProcessingCommand = reader.ReadLine();
                    if (isProcessingCommand == "True" || isProcessingCommand == "true")
                    {
                        ProcessingCommand = true;
                    }
                    else
                    {
                        ProcessingCommand = false;
                    }

                    _isReady = true;
                }
                else
                {
                    BotToken = string.Empty;
                    ChatId = 0;
                    ProcessingCommand = false;
                    _isReady = false;
                }
            }
            catch
            {
                // ignore
            }
        }

        /// <summary>
        /// Save initial data
        /// - Cохранить установочные данные
        /// </summary>
        public void Save()
        {
            try
            {
                using StreamWriter writer = new StreamWriter(@"Engine\telegramSet.txt");
                writer.WriteLine(BotToken);
                writer.WriteLine(ChatId);
                writer.WriteLine(ProcessingCommand);

                if(string.IsNullOrEmpty(BotToken) == false &&
                    ChatId != 0)
                {
                    _isReady = true;
                }
            }
            catch
            {
                // ignore
            }
        }

        /// <summary>
        /// Show settings window
        /// - Показать окно настроек
        /// </summary>
        public void ShowDialog()
        {
            ServerTelegramDeliveryUi ui = new ServerTelegramDeliveryUi();
            ui.ShowDialog();
        }
    }
    
    #region Helper

    public enum Mode
    {
        Off,
        On
    }
    
    /// <summary>
    /// Commands sent to the bot
    /// - Посылаемые боту команды
    /// </summary>
    public enum Command
    {
        None,
        StopBot,
        StartBot,
        StopAllBots,
        StartAllBots,
        CancelActiveOrdersForBot,
        CancelAllActiveOrders,
        GetStatus
    }

    #endregion
}
