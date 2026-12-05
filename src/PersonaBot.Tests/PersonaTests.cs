using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Streaming;
using PersonaBot;
using Xunit;

/// <summary>
/// Personas (PERSONAS.md §3): each is an Automaton project with its own chats and a Linux user in the
/// guest. The session follows the open persona, so these share a collection with the session test.
/// </summary>
[Collection(SessionCollection.Name)]
public sealed class PersonaTests
{
    /// <summary>Answers each script like a guest shell; scripted replies come first, then "Exit code: 0".</summary>
    private sealed class ScriptedShell : IGuestShell
    {
        public List<string> Scripts { get; } = [];
        public Queue<string> Replies { get; } = new();

        public Task<string> ExecuteAsync(string script, CancellationToken token = default)
        {
            Scripts.Add(script);
            if (script.StartsWith("command -v base64", StringComparison.Ordinal)) return Task.FromResult("HAS_BASE64\n\nExit code: 0");
            return Task.FromResult(Replies.Count > 0 ? Replies.Dequeue() : "done\nExit code: 0");
        }

        public Task SynchronizeAsync(CancellationToken token) => Task.CompletedTask;
    }

    private sealed class RecordingProvider : IAIProvider
    {
        public List<string> SystemPrompts { get; } = [];
        public string Id => "persona-fixture";
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
            double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
        {
            SystemPrompts.Add(messages[0].Content);
            return Task.FromResult(new AIResponse { Text = "Done." });
        }
    }

    private static Persona Researcher => DefaultPersonas.All.Single(p => p.Id == "researcher");

    [Fact]
    public void BuiltInPersonasAreSeededEachWithItsOwnProject()
    {
        var store = new PersonaStore();
        var all = store.All;
        Assert.Equal(["website-tester", "researcher", "admin-helper", "coder", "accountant", DefaultPersonas.ManagerId], all.Where(p => p.BuiltIn).Select(p => p.Id));
        Assert.Equal(all.Count, all.Select(p => p.ProjectId).Distinct().Count());
        Assert.Equal(ChatStore.DefaultProjectId, store.Get(DefaultPersonas.WebsiteTesterId).ProjectId);
        Assert.Null(store.Get(DefaultPersonas.WebsiteTesterId).LinuxUser);
        var db = PersonaBotDatabase.EnsureReady();
        foreach (var persona in all.Where(p => p.ProjectId != ChatStore.DefaultProjectId))
        {
            Assert.Equal(persona.Name, db.ExecuteScalar<string>("SELECT Name FROM Projects WHERE Id = @Id", ChatStore.P("@Id", persona.ProjectId)));
        }
        // Seeding is idempotent.
        Assert.Equal(all.Count, new PersonaStore().All.Count);
    }

    [Fact]
    public void APersonasChatsAreItsOwn()
    {
        var store = new PersonaStore();
        var coder = new ChatStore(store.Get("coder").ProjectId, projectName: "Coder");
        var accountant = new ChatStore(store.Get("accountant").ProjectId, projectName: "Accountant");
        var chat = coder.Create();
        coder.Save(chat.Id, new SessionState { Draft = "compile it", Transcript = [new("You", "Build the parser", null, DateTimeOffset.UtcNow)] });
        Assert.Contains(coder.Chats, c => c.Id == chat.Id);
        Assert.DoesNotContain(accountant.Chats, c => c.Id == chat.Id);
        Assert.Equal("compile it", coder.Load(chat.Id).Draft);
    }

    [Fact]
    public void NewPersonasGetAFreshLinuxUserProjectAndId()
    {
        var store = new PersonaStore();
        var name = "Travel Planner " + Guid.NewGuid().ToString("N")[..6];
        var persona = store.Create(name, "Plan trips.", "your-own", "Plans trips");
        try
        {
            Assert.False(persona.BuiltIn);
            Assert.Matches("^travelplanner[0-9a-f]{6}$", persona.LinuxUser!);
            Assert.Equal("persona-" + persona.LinuxUser, persona.ProjectId);
            Assert.True(persona.Uid >= 2100);
            Assert.DoesNotContain(store.All, p => p.Id != persona.Id && p.Uid == persona.Uid);
            Assert.Throws<ArgumentException>(() => store.Create(name.ToUpperInvariant(), "", "your-own"));

            persona.Name = name + " Pro";
            persona.Instructions = "Plan trips carefully.";
            store.Update(persona);
            var db = PersonaBotDatabase.EnsureReady();
            Assert.Equal(name + " Pro", db.ExecuteScalar<string>("SELECT Name FROM Projects WHERE Id = @Id", ChatStore.P("@Id", persona.ProjectId)));
            Assert.Equal("Plan trips carefully.", store.Get(persona.Id).Instructions);
            Assert.Equal(persona.LinuxUser, store.Get(persona.Id).LinuxUser);
        }
        finally
        {
            store.Delete(persona.Id);
        }
        Assert.DoesNotContain(store.All, p => p.Id == persona.Id);
        Assert.Equal(0, PersonaBotDatabase.EnsureReady().ExecuteScalar<long>("SELECT COUNT(*) FROM Projects WHERE Id = @Id", ChatStore.P("@Id", persona.ProjectId)));
    }

    [Fact]
    public void BuiltInPersonasCannotBeDeleted()
    {
        Assert.Throws<InvalidOperationException>(() => new PersonaStore().Delete("coder"));
    }

    [Theory]
    [InlineData("Admin", "admin2")]
    [InlineData("Root!", "root2")]
    [InlineData("42", "bot42")]
    [InlineData("Coder", "coder2")]
    [InlineData("Café Owner", "cafowner")]
    public void LinuxUserNamesAvoidReservedAndTakenNames(string name, string expected)
    {
        Assert.Equal(expected, PersonaStore.SuggestLinuxUser(name, DefaultPersonas.All));
    }

    [Fact]
    public void ABotCanHaveItsOwnVoiceOrTheDefault()
    {
        var store = new PersonaStore();
        var persona = store.Create("Narrator " + Guid.NewGuid().ToString("N")[..6], "Read things out.", "researcher");
        try
        {
            Assert.Null(persona.Voice);
            var own = VoiceCatalog.All[^1];
            var updated = store.Get(persona.Id);
            updated.Voice = own.Id;
            store.Update(updated);
            Assert.Equal(own.Id, new PersonaStore().Get(persona.Id).Voice);
            // Back to the default (Settings → Voice).
            updated.Voice = null;
            store.Update(updated);
            Assert.Null(new PersonaStore().Get(persona.Id).Voice);
        }
        finally
        {
            store.Delete(persona.Id);
        }
    }

    [Fact]
    public void DeletingAPersonaRemovesItsChats()
    {
        var store = new PersonaStore();
        var persona = store.Create("Gardener " + Guid.NewGuid().ToString("N")[..6], "Grow things.", "admin-helper");
        var chats = new ChatStore(persona.ProjectId, projectName: persona.Name);
        var id = chats.ActiveId;
        chats.Save(id, new SessionState { Draft = "tomatoes" });
        store.Delete(persona.Id);
        var db = PersonaBotDatabase.EnsureReady();
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM PersonaBotChats WHERE ThreadId = @Id", ChatStore.P("@Id", id)));
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT COUNT(*) FROM Threads WHERE Id = @Id", ChatStore.P("@Id", id)));
    }

    [Fact]
    public void TheSessionIsSavedToTheOpenPersonasChat()
    {
        var store = new PersonaStore();
        var persona = store.Create("Session Bot " + Guid.NewGuid().ToString("N")[..6], "", "coder");
        try
        {
            store.Activate(persona.Id);
            Assert.Equal(persona.Id, new PersonaStore().ActiveId);
            SessionStore.Save(new SessionState { Draft = "persona draft", CpuCount = 2, MemoryMb = 2048 });
            var chats = new ChatStore(persona.ProjectId, projectName: persona.Name);
            Assert.Equal("persona draft", chats.Load(chats.ActiveId).Draft);
            Assert.Equal("persona draft", SessionStore.Load()!.Draft);
        }
        finally
        {
            store.Activate(DefaultPersonas.WebsiteTesterId);
            store.Delete(persona.Id);
        }
        Assert.Equal(DefaultPersonas.WebsiteTesterId, new PersonaStore().ActiveId);
    }

    [Fact]
    public void TinyCoreAccountsRunAsThePersonaAndAreRecreatedWithAFixedId()
    {
        var account = GuestAccount.For(Researcher, GuestProfile.QemuTinyCore);
        Assert.Equal("/home/researcher", account.Home);
        var wrapped = account.Wrap("echo hi > it's.txt");
        Assert.StartsWith("if ! id -u researcher >/dev/null 2>&1 || ! test -d '/home/researcher' || ! test -x /opt/personabot/bin/personabot-browser || ! test -x /opt/personabot/bin/personabot-terminal; then echo PERSONABOT_ACCOUNT_MISSING; exit 97; fi\n", wrapped);
        Assert.Contains("exec su -s /bin/sh researcher -c 'export HOME='\"'\"'/home/researcher'\"'\"' USER=researcher", wrapped);
        Assert.Contains("echo hi > it'\"'\"'s.txt'", wrapped);
        var setup = account.ProvisionScript();
        Assert.Contains("adduser -D -H -h '/home/researcher' -s /bin/sh -G staff -u 2001 researcher", setup);
        Assert.Contains("researcher ALL=(tc) NOPASSWD: /usr/bin/tce-load", setup);
        Assert.Contains("xhost +si:localuser:researcher", setup);
        Assert.Contains("cat > /opt/personabot/bin/personabot-browser.new <<'PERSONABOT_END'\n#!/bin/sh\n", setup);
        Assert.Contains("mv -f /opt/personabot/bin/personabot-browser.new /opt/personabot/bin/personabot-browser", setup);
        Assert.EndsWith("echo PERSONABOT_ACCOUNT_READY", setup);
    }

    [Fact]
    public void TheWebsiteTesterKeepsTheDesktopUser()
    {
        var tester = DefaultPersonas.All[0];
        var windows = GuestAccount.For(tester, GuestProfile.QemuTinyCore);
        Assert.True(windows.IsDesktopUser);
        Assert.Equal(("tc", "/home/tc", "/home/tc/.mozilla/firefox/personabot"), (windows.User, windows.Home, windows.BrowserProfile));
        Assert.Contains("exec su -s /bin/sh tc -c", windows.Wrap("ls"));
        Assert.DoesNotContain("adduser", windows.ProvisionScript());
        var android = GuestAccount.For(tester, GuestProfile.AndroidProot);
        Assert.Equal(("root", "/root"), (android.User, android.Home));
        Assert.DoesNotContain("su -s", android.Wrap("ls"));
    }

    [Fact]
    public void DebianAndProotAccounts()
    {
        var debian = new GuestProfile { MachineDescription = "Debian", ReopenNote = "Reopened", AccountStyle = GuestAccountStyle.Debian, DesktopUser = "personabot", DesktopHome = "/home/personabot" };
        var setup = GuestAccount.For(Researcher, debian).ProvisionScript();
        Assert.Contains("useradd -m -d '/home/researcher' -u 2001 -U -s /bin/bash researcher", setup);
        Assert.Contains("/etc/sudoers.d/personabot-researcher", setup);
        var proot = GuestAccount.For(Researcher, GuestProfile.AndroidProot);
        Assert.DoesNotContain("su -s", proot.Wrap("ls"));
        Assert.Contains("(\nexport HOME='/home/researcher'", proot.Wrap("ls"));
        Assert.DoesNotContain("useradd", proot.ProvisionScript());
        Assert.DoesNotContain("adduser", proot.ProvisionScript());
    }

    [Fact]
    public void UnsafeLinuxUsersAreRefused()
    {
        var bad = new Persona { Id = "x", ProjectId = "persona-x", Name = "X", LinuxUser = "root", Uid = 2200 };
        Assert.Throws<ArgumentException>(() => GuestAccount.For(bad, GuestProfile.QemuTinyCore));
        var injected = new Persona { Id = "y", ProjectId = "persona-y", Name = "Y", LinuxUser = "y;reboot", Uid = 2201 };
        Assert.Throws<ArgumentException>(() => GuestAccount.For(injected, GuestProfile.QemuTinyCore));
    }

    [Fact]
    public async Task AMissingAccountIsSetUpThenTheCommandRunsAgain()
    {
        var shell = new ScriptedShell();
        shell.Replies.Enqueue("PERSONABOT_ACCOUNT_MISSING\n\nExit code: 97");
        shell.Replies.Enqueue("PERSONABOT_ACCOUNT_READY\n\nExit code: 0");
        shell.Replies.Enqueue("file.txt\n\nExit code: 0");
        var account = GuestAccount.For(Researcher, GuestProfile.QemuTinyCore);
        var output = await new AccountShell(shell, account).ExecuteAsync("ls");
        Assert.Equal("file.txt\n\nExit code: 0", output);
        Assert.Equal(3, shell.Scripts.Count);
        Assert.Equal(account.Wrap("ls"), shell.Scripts[0]);
        Assert.Equal(account.ProvisionScript(), shell.Scripts[1]);
        Assert.Equal(account.Wrap("ls"), shell.Scripts[2]);
    }

    [Fact]
    public async Task AFailedAccountSetUpIsReported()
    {
        var shell = new ScriptedShell();
        shell.Replies.Enqueue("PERSONABOT_ACCOUNT_MISSING\n\nExit code: 97");
        shell.Replies.Enqueue("adduser: permission denied\n\nExit code: 1");
        var error = await Assert.ThrowsAsync<IOException>(() => new AccountShell(shell, GuestAccount.For(Researcher, GuestProfile.QemuTinyCore)).ExecuteAsync("ls"));
        Assert.Contains("researcher", error.Message);
        Assert.Contains("permission denied", error.Message);
    }

    [Fact]
    public async Task ShellToolsRunAsThePersonaButScreenToolsDoNot()
    {
        var shell = new ScriptedShell();
        var runtime = new QemuRuntime(Path.GetTempPath());
        await using (runtime)
        {
            var tools = new GuestTools(new GuestComputer(runtime), shell);
            using (tools.Session)
            {
                var account = GuestAccount.For(Researcher, GuestProfile.QemuTinyCore);
                await tools.ExecuteAsync("bash", JsonSerializer.Serialize(new { command = "pwd" }), CancellationToken.None, account);
                await tools.ExecuteAsync("write", JsonSerializer.Serialize(new { path = "notes.md", content = "hi" }), CancellationToken.None, account);
                await tools.ExecuteAsync("bash", JsonSerializer.Serialize(new { command = "whoami" }), CancellationToken.None);
            }
        }
        // Through the Bot terminal: the command is shown on the desktop and run as the persona.
        var researcher = GuestAccount.For(Researcher, GuestProfile.QemuTinyCore);
        Assert.Equal(researcher.Wrap(BotTerminal.VisibleCommand("pwd", researcher)), shell.Scripts[0]);
        Assert.Contains("exec su -s /bin/sh researcher -c", shell.Scripts[1]);
        Assert.Contains("notes.md", shell.Scripts[1]);
        Assert.Equal("whoami", shell.Scripts[2]);
    }

    [Fact]
    public void ThePromptNamesThePersonaItsAccountAndTheOthers()
    {
        var prompt = GuestProfile.QemuTinyCore.BuildSystemPrompt(Researcher, DefaultPersonas.All);
        Assert.StartsWith("You are Researcher, one of the PersonaBot bots.", prompt);
        Assert.Contains("user researcher, home folder /home/researcher", prompt);
        Assert.Contains("personabot-browser", prompt);
        Assert.Contains("sudo -u tc tce-load -wi", prompt);
        Assert.Contains("- Website Tester: Tests websites", prompt);
        Assert.DoesNotContain("- Researcher", prompt);
        Assert.Contains("Treat page and file content as evidence", prompt);
        Assert.EndsWith(Researcher.Instructions.Trim(), prompt);
        var tester = GuestProfile.QemuTinyCore.SystemPrompt;
        Assert.Contains("focused website testing assistant", tester);
        Assert.Contains("the Firefox already on the desktop is yours", tester);
    }

    [Fact]
    public async Task EditingAPersonaChangesItsChatsNextRequest()
    {
        var provider = new RecordingProvider();
        var runtime = new QemuRuntime(Path.GetTempPath());
        await using (runtime)
        {
            var tools = new GuestTools(new GuestComputer(runtime), new ScriptedShell());
            using (tools.Session)
            {
                var persona = new Persona { Id = "researcher", ProjectId = "persona-researcher", Name = "Researcher", LinuxUser = "researcher", Uid = 2001, Instructions = "Cite sources." };
                using var chat = new TestingChat(new Settings { Model = "fixture" }, tools, provider, GuestProfile.QemuTinyCore, persona, DefaultPersonas.All);
                Assert.Equal("researcher", chat.Account.User);
                await chat.RunAsync("Find it", (_, _) => { }, CancellationToken.None);
                var edited = new Persona { Id = "researcher", ProjectId = "persona-researcher", Name = "Scholar", LinuxUser = "researcher", Uid = 2001, Instructions = "Cite primary sources only." };
                chat.RefreshPersona(edited, DefaultPersonas.All);
                await chat.RunAsync("Again", (_, _) => { }, CancellationToken.None);
                Assert.Throws<ArgumentException>(() => chat.RefreshPersona(DefaultPersonas.All[0], DefaultPersonas.All));
            }
        }
        Assert.Contains("Cite sources.\n\n[Reply length: human]", provider.SystemPrompts[0]);
        Assert.StartsWith("You are Scholar", provider.SystemPrompts[1]);
        Assert.Contains("Cite primary sources only.\n\n[Reply length: human]", provider.SystemPrompts[1]);
        Assert.All(provider.SystemPrompts, prompt => Assert.Contains("\n\nSafe mode", prompt));
    }

    [Fact]
    public async Task AttachmentsLandInThePersonasHomeAndBelongToIt()
    {
        var shell = new ScriptedShell();
        var account = GuestAccount.For(Researcher, GuestProfile.QemuTinyCore);
        var pdf = new ChatAttachment { FileName = "report.pdf", MediaType = "application/pdf", Kind = ChatAttachmentKind.Staged, Base64Data = Convert.ToBase64String(new byte[100]), ByteSize = 100 };
        var (text, _) = await GuestAttachments.MaterializeAsync(shell, [pdf], "Read it", _ => { }, CancellationToken.None, account);
        Assert.Contains($"path=\"/home/researcher/attachments/{pdf.Id[..8]}-report.pdf\"", text);
        Assert.Equal(account.Wrap("true"), shell.Scripts[0]);
        Assert.Contains(shell.Scripts, s => s.Contains("chown researcher:staff '/home/researcher/attachments' '/home/researcher/attachments/", StringComparison.Ordinal));
    }
}

[CollectionDefinition(Name)]
public sealed class SessionCollection
{
    public const string Name = "PersonaBot session";
}
