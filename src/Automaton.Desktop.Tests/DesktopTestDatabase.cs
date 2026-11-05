using System.Runtime.CompilerServices;
using Automaton.Core.Services;

namespace Automaton.Desktop.Tests;

/// <summary>These tests save chats and settings, so they must never reach the real config.db.</summary>
internal static class DesktopTestDatabase
{
    [ModuleInitializer]
    internal static void UseOwnDatabase() => ConfigDatabase.ConfigureDatabaseFileName("automaton-desktop-tests.db");
}
