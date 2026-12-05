using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Tools.Tools;

namespace PersonaBot;

internal static class ManagerConversation
{
    internal const string ListWork = "manager_list_work";
    internal const string MessageWorker = "manager_message_worker";
    internal const string ReadWorkerReply = "manager_read_worker_reply";
    internal const string UpdateGoal = "manager_update_goal";
    internal static QuestionTool Questions { get; } = new(new InboxService());

    internal static Dictionary<string, JsonSchema> Schemas() => new()
    {
        [ListWork] = new()
        {
            Description = "Read the bots, their saved chats, and their current goals in this workspace. Use the returned chat and goal IDs for other Manager tools.",
            Properties = new()
            {
                ["bot"] = new() { Description = "Optional bot name or ID to narrow the list." }
            }
        },
        [MessageWorker] = new()
        {
            Description = "Send a direct instruction to the bot in an existing chat and wait for its actual reply. Include the existing goal ID when the instruction belongs to a goal. Use only when the person asks you to delegate work or get a reply.",
            Properties = new()
            {
                ["chat_id"] = new() { Description = "Worker chat ID from manager_list_work." },
                ["goal_id"] = new() { Description = "Optional goal ID from that same chat." },
                ["message"] = new() { Description = "The specific action or question to relay, within the person's request." }
            },
            Required = ["chat_id", "message"]
        },
        [ReadWorkerReply] = new()
        {
            Description = "Retrieve the actual reply to the latest Manager instruction in a worker’s chat. This reads the existing result without prompting the worker again.",
            Properties = new() { ["chat_id"] = new() { Description = "Worker chat ID from manager_list_work." } },
            Required = ["chat_id"]
        },
        [UpdateGoal] = new()
        {
            Description = "Change a worker's goal description or move it first or last. Use only when the person requests this change. Goal ownership and success criteria remain with the worker.",
            Properties = new()
            {
                ["chat_id"] = new() { Description = "Worker chat ID from manager_list_work." },
                ["goal_id"] = new() { Description = "Goal ID from that chat." },
                ["description"] = new() { Description = "Optional replacement goal description." },
                ["position"] = new() { Description = "Optional change to the goal's order.", Enum = ["first", "last"] }
            },
            Required = ["chat_id", "goal_id"]
        },
        [Questions.Id] = new()
        {
            Description = "Ask the person a concrete question with choices or a typed answer in this chat. Use it only when a decision or clarification is needed.",
            Properties = Questions.Parameters.Properties.Where(property => property.Key is not ("broadcast" or "title"))
                .ToDictionary(property => property.Key, property => property.Value),
            Required = ["question"]
        }
    };
}
