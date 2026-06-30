namespace OsEngine.Logging
{
    // DTO для разбора ответов Telegram Bot API (getUpdates). Вынесены из ServerTelegram.cs,
    // который зависит от System.Windows (WPF) и не может компилироваться в кросс-платформенном
    // тест-проекте. Эти классы — чистые POCO без зависимостей и переиспользуются в unit-тестах.

    public class Response
    {
        public bool ok { get; set; }
        public ResultTelegram[] result { get; set; }
    }

    public class ResultTelegram
    {
        public int update_id { get; set; }
        public Callback_Query callback_query { get; set; }
        public Message message { get; set; }
    }

    public class Callback_Query
    {
        public string id { get; set; }
        public From from { get; set; }
        public Message message { get; set; }
        public string chat_instance { get; set; }
        public string data { get; set; }
    }

    public class From
    {
        public int id { get; set; }
        public bool is_bot { get; set; }
        public string first_name { get; set; }
        public string last_name { get; set; }
        public string username { get; set; }
        public string language_code { get; set; }
    }

    public class Message
    {
        public int message_id { get; set; }
        public From1 from { get; set; }
        public Chat chat { get; set; }
        public int date { get; set; }
        public string text { get; set; }
        public Reply_Markup reply_markup { get; set; }
    }

    public class From1
    {
        public long id { get; set; }
        public bool is_bot { get; set; }
        public string first_name { get; set; }
        public string username { get; set; }
    }

    public class Chat
    {
        public long id { get; set; }
        public string first_name { get; set; }
        public string last_name { get; set; }
        public string username { get; set; }
        public string type { get; set; }
    }

    public class Reply_Markup
    {
        public Inline_Keyboard[][] inline_keyboard { get; set; }
    }

    public class Inline_Keyboard
    {
        public string text { get; set; }
        public string callback_data { get; set; }
    }
}
