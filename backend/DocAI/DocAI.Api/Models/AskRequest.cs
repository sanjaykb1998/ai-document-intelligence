namespace DocAI.Api.Models
{
    public class AskRequest
    {
        public string Query { get; set; }

        public List<ChatTurn>? History { get; set; }

        public List<Guid>? DocumentIds { get; set; }
    }

    public class ChatTurn
    {
        public string Role { get; set; }

        public string Content { get; set; }
    }
}
