using System.Text.Json;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

using Debug = AutomatonDebug;

/// <summary>
/// Tool for asking user questions.
/// </summary>
public class QuestionTool : BaseTool<QuestionToolParameters>
{
    public override string Id => "question";

    public override string Description => "Ask the user questions during execution. This allows you to gather user preferences or requirements, clarify ambiguous instructions, get decisions on implementation choices, or offer choices about what direction to take.";

    public override JsonSchema Parameters { get; }

    public QuestionTool()
    {
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["question"] = Property("string", "The complete question to ask the user. Should be clear, specific, and end with a question mark."),
                ["options"] = new JsonSchemaProperty
                {
                    Type = "array",
                    Description = "The available choices for this question (2-4 options). Each option should be a distinct, mutually exclusive choice (unless multiSelect is enabled).",
                    Items = new JsonSchema
                    {
                        Type = "object",
                        Properties = new Dictionary<string, JsonSchemaProperty>
                        {
                            ["label"] = Property("string", "The display text for this option"),
                            ["description"] = Property("string", "A brief description of this option"),
                            ["markdown"] = Property("string", "Optional markdown content for this option")
                        },
                        Required = new List<string> { "label" }
                    }
                },
                ["multiSelect"] = Property("boolean", "Allow the user to select multiple options instead of just one. Default: false.")
            },
            new List<string> { "question" }
        );
    }

    protected override async Task<ToolResult> ExecuteInternalAsync(QuestionToolParameters parameters, ToolContext context)
    {
        Debug.Log(Debug.DEBUG_INFO, $"[QuestionTool.ExecuteInternalAsync] Entering for question: {parameters.Question}");
        
        if (string.IsNullOrEmpty(parameters.Question))
        {
            Debug.Log(Debug.DEBUG_ERROR, $"[QuestionTool.ExecuteInternalAsync] question is required");
            throw new ArgumentException("question is required");
        }

        Debug.Log(Debug.DEBUG_INFO, $"[QuestionTool.ExecuteInternalAsync] Showing question with {parameters.Options?.Count ?? 0} options");

        if (context.AskQuestionCallback == null)
        {
            Debug.Log(Debug.DEBUG_ERROR, "[QuestionTool.ExecuteInternalAsync] No interactive question handler is configured");
            throw new InvalidOperationException("Question tool requires an interactive question handler.");
        }

        var questionRequest = new QuestionRequest
        {
            Question = parameters.Question,
            MultiSelect = parameters.MultiSelect,
            Options = parameters.Options?
                .Select(option => new QuestionChoice
                {
                    Label = option.Label,
                    Description = option.Description,
                    Markdown = option.Markdown
                })
                .ToList() ?? new List<QuestionChoice>()
        };

        var response = await context.AskQuestionCallback(questionRequest);
        var selectedOptions = response.SelectedOptions.Count > 0
            ? response.SelectedOptions
            : !string.IsNullOrWhiteSpace(response.Answer)
                ? new List<string> { response.Answer }
                : new List<string>();
        var answer = !string.IsNullOrWhiteSpace(response.Answer)
            ? response.Answer
            : string.Join(", ", selectedOptions);

        var output = new System.Text.StringBuilder();
        output.AppendLine($"Question: {parameters.Question}");
        output.AppendLine();

        if (parameters.Options != null && parameters.Options.Any())
        {
            output.AppendLine("Options:");
            for (int i = 0; i < parameters.Options.Count; i++)
            {
                var option = parameters.Options[i];
                output.AppendLine($"  {i + 1}. {option.Label}");
                if (!string.IsNullOrEmpty(option.Description))
                {
                    output.AppendLine($"     {option.Description}");
                }
            }

            if (parameters.MultiSelect)
            {
                output.AppendLine("(You can select multiple options, separated by commas)");
            }
        }
        else
        {
            output.AppendLine("(Please provide your answer)");
        }

        output.AppendLine($"User answered: {answer}");

        Debug.Log(Debug.DEBUG_INFO, $"[QuestionTool.ExecuteInternalAsync] Completed, answer: {answer}");
        
        return new ToolResult
        {
            Title = "User Question",
            Output = output.ToString(),
            Metadata = new Dictionary<string, object>
            {
                ["question"] = parameters.Question,
                ["answer"] = answer,
                ["selectedOptions"] = selectedOptions,
                ["options"] = parameters.Options?.Count ?? 0,
                ["multiSelect"] = parameters.MultiSelect
            }
        };
    }
}
