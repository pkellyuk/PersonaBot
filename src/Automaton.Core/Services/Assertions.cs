using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

namespace Automaton.Core.Services {

    public static class Assertions
    {
        public static void Assert(bool condition, string message, string? detailMessage = null, [CallerMemberName] string? callerName = null)
        {
            if (condition) return;
            var fullMessage = BuildAssertionMessage(message, detailMessage, callerName);
            AutomatonDebug.LogError($"Assertion failed in {callerName}: {message}");
            throw new InvalidOperationException(fullMessage);
        }

        public static void AssertNotNullOrEmpty(string? value, string parameterName)
        {
            Assert(!string.IsNullOrWhiteSpace(value), $"Parameter '{parameterName}' must not be null or empty");
        }

        public static void AssertNotNull(object? value, string parameterName)
        {
            Assert(value != null, $"Parameter '{parameterName}' must not be null");
        }

        public static void AssertInRange(int value, int minValue, int maxValue, string parameterName)
        {
            Assert(value >= minValue && value <= maxValue, $"Parameter '{parameterName}' must be between {minValue} and {maxValue}");
        }

        public static void AssertPositive(int value, string parameterName)
        {
            AssertInRange(value, 1, int.MaxValue, parameterName);
        }

        [DebuggerStepThrough]
        public static void DebugAssert(bool condition, string message)
        {
            Debug.Assert(condition, message);
        }

        private static string BuildAssertionMessage(string message, string? detailMessage, string? callerName)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(callerName))
            {
                sb.AppendLine($"Location: {callerName}");
            }
            sb.AppendLine(message);
            if (!string.IsNullOrWhiteSpace(detailMessage))
            {
                sb.AppendLine();
                sb.AppendLine("Details:");
                sb.AppendLine(detailMessage);
            }
            sb.AppendLine();
            sb.AppendLine("This assertion has been violated. The application will now stop.");
            return sb.ToString();
        }
    }
}
