using System.Diagnostics;

namespace PersonaBot;

/// <summary>
/// Bots' skills (SkillLibrary): after the machine starts, when a chat or bot opens, and after each task, the open bot's
/// skills are read from its home and listed in its instructions. After a task, a changed skills folder is copied to the
/// PC; on a machine where the bot has none (new or wiped), the PC's copy is put back first.
/// </summary>
public sealed partial class PersonaBotView
{
    /// <summary>The fingerprint of each bot's skills folder when it was last copied to the PC.</summary>
    private readonly Dictionary<string, string> _skillsCopied = new(StringComparer.Ordinal);
    private bool _readingSkills;

    private async Task RefreshSkillsAsync(string why, bool backup)
    {
        var vm = _vm;
        var chat = _chat;
        var persona = _persona;
        if (vm == null || chat == null || _closing || _readingSkills || _preview)
        {
            Trace.WriteLine($"PersonaBotView.RefreshSkillsAsync: skipped ({why}): vm={vm != null}, chat={chat != null}, closing={_closing}, busy={_readingSkills}");
            return;
        }
        if (CurrentProfile.AccountStyle is not (GuestAccountStyle.Debian or GuestAccountStyle.SharedRoot))
        {
            Trace.WriteLine($"PersonaBotView.RefreshSkillsAsync: skipped ({why}): no skills on {CurrentProfile.AccountStyle} machines");
            return;
        }
        Trace.WriteLine($"PersonaBotView.RefreshSkillsAsync enter ({why}): {persona.Id}, backup={backup}");
        _readingSkills = true;
        try
        {
            var shell = new AccountShell(vm.Shell, GuestAccount.For(persona, CurrentProfile));
            var host = SkillLibrary.HostFolder(persona.Id);
            var skills = await SkillLibrary.ListAsync(shell, _lifetime.Token);
            if (skills.Count == 0 && SkillLibrary.HasBackup(host))
            {
                // A new or wiped machine: the bot gets back what it knew.
                SetStatus(Loc.Format("Putting {0}'s skills back on this computer…", persona.Name));
                var restored = await SkillLibrary.RestoreAsync(shell, host, _lifetime.Token);
                skills = await SkillLibrary.ListAsync(shell, _lifetime.Token);
                _skillsCopied.Remove(persona.Id);
                SetStatus(Loc.Format("Put back {0} of {1}'s skills ({2} files) from this PC.", skills.Count, persona.Name, restored));
            }
            // Still the same bot's chat on the same machine.
            if (ReferenceEquals(_chat, chat) && ReferenceEquals(_vm, vm)) chat.SetSkills(skills);
            if (backup)
            {
                var fingerprint = await SkillLibrary.FingerprintAsync(shell, _lifetime.Token);
                if (fingerprint != "none" && (!_skillsCopied.TryGetValue(persona.Id, out var copied) || copied != fingerprint))
                {
                    var files = await SkillLibrary.BackupAsync(shell, host, _lifetime.Token);
                    _skillsCopied[persona.Id] = fingerprint;
                    Trace.WriteLine($"PersonaBotView.RefreshSkillsAsync: copied {files} file(s) of {persona.Id}'s skills to {host}");
                }
            }
            Trace.WriteLine($"PersonaBotView.RefreshSkillsAsync exit: {persona.Id} has {skills.Count} skill(s)");
        }
        catch (OperationCanceledException) { Trace.WriteLine("PersonaBotView.RefreshSkillsAsync exit: cancelled"); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            // Never in the way: skills are read again next time.
            Trace.TraceWarning($"PersonaBotView.RefreshSkillsAsync: {persona.Id}'s skills couldn't be read or copied: {ex}");
        }
        finally { _readingSkills = false; }
    }
}
