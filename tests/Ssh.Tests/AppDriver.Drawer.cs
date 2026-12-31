using System.Runtime.CompilerServices;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

// The driver: the drawer, its menus and the questions.
internal sealed partial class AppDriver
{
    /// <summary>
    /// Waits for a question in the header bar (the app's own prompt, not a
    /// system dialog) and returns its text. Cancel must be the default, and
    /// the action when a connected tab, a window or the app closes (PLAN.md 7); when it does not get the keyboard, the failure says where the
    /// keyboard is, and <paramref name="step"/> which wait it was.
    /// </summary>
    public async Task<string> WaitConfirmAsync(string? step = null)
    {
        await WaitAsync(() => IsShown("ConfirmCancelButton"), TimeSpan.FromSeconds(10), "the question in the header");
        try
        {
            string text = Text("ConfirmText");
            bool closes = text.StartsWith("close ", StringComparison.Ordinal) ||
                text.EndsWith("close all?", StringComparison.Ordinal) || text.EndsWith("close it?", StringComparison.Ordinal) || text.EndsWith("exit?", StringComparison.Ordinal);
            string button = closes ? "ConfirmYesButton" : "ConfirmCancelButton";
            await WaitAsync(() => Get(button).Current.HasKeyboardFocus, TimeSpan.FromSeconds(5), $"{button} as the default for '{text}'");
        }
        catch (TimeoutException ex)
        {
            string where = step is null ? string.Empty : $" at: {step}";
            throw new AssertFailedException($"{ex.Message}{where}{Environment.NewLine}{KeyboardReport()}");
        }

        if (Dialog() is not null)
        {
            throw new InvalidOperationException("a system dialog appeared instead of the header question");
        }

        return Text("ConfirmText");
    }

    public void ConfirmYes() => Invoke("ConfirmYesButton");
    public void ConfirmCancel() => Invoke("ConfirmCancelButton");

    /// <summary>The drawer is up: the saved sessions are reachable.</summary>
    public async Task ShowDrawerAsync()
    {
        // The form's dialog is modal: a test that wants the drawer dismisses it
        // the way a person would, with the form's Cancel.
        if (Find("ConnectDialog") is not null)
        {
            Invoke("CancelDialogButton");
            await WaitAsync(() => Find("ConnectDialog") is null, TimeSpan.FromSeconds(10), "the dialog closed for the drawer");
        }

        await WaitAsync(() => Find("DrawerButton") is not null, TimeSpan.FromSeconds(10), "the drawer button");
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (!IsShown("SessionDrawer"))
            {
                Invoke("DrawerButton");
            }

            try
            {
                await WaitAsync(() => IsShown("SessionDrawer"), TimeSpan.FromSeconds(2), "the session drawer");
                return;
            }
            catch (TimeoutException) when (attempt < 3)
            {
                await Task.Delay(200);
            }
        }

        throw new TimeoutException(
            $"the session drawer did not stay open; last overlay close: {LastOverlayCloseReason()}");
    }

    /// <summary>
    /// Runs <paramref name="look"/> with the drawer open, and again if the drawer closed meanwhile: the app closes it
    /// when another program's window comes to the front, and then a row is missing for the wrong reason.
    /// </summary>
    public async Task InDrawerAsync(Action look)
    {
        ArgumentNullException.ThrowIfNull(look);
        for (int attempt = 0; attempt < 4; attempt++)
        {
            await ShowDrawerAsync();
            try
            {
                look();
                if (DrawerIsOpen())
                {
                    return;
                }
            }
            catch (Exception) when (!DrawerIsOpen())
            {
                // Looked at a drawer that was closing.
            }

            await Task.Delay(200);
        }

        throw new TimeoutException($"the drawer closed at every look; last overlay close: {LastOverlayCloseReason()}");
    }

    /// <summary>
    /// Runs <paramref name="look"/> in a drawer that must have stayed open, for a check that opening it again would
    /// change (an Undo offer, a filter) or that would hold in a closed one.
    /// </summary>
    public void InOpenDrawer(Action look)
    {
        ArgumentNullException.ThrowIfNull(look);
        look();
        if (!DrawerIsOpen())
        {
            throw new InvalidOperationException($"the drawer closed before it was read; last overlay close: {LastOverlayCloseReason()}");
        }
    }

    /// <summary>The app's own word; a drawer that slides out can still be seen.</summary>
    private bool DrawerIsOpen() => Find("DrawerButton")?.Current.ItemStatus == "on";

    /// <summary>The drawer, once <paramref name="ready"/> holds in it.</summary>
    public async Task ShowDrawerAsync(Func<bool> ready, string what)
    {
        ArgumentNullException.ThrowIfNull(ready);
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(15))
        {
            bool holds = false;
            await InDrawerAsync(() =>
            {
                holds = false; // an earlier look at a drawer that closed does not count
                try
                {
                    holds = ready();
                }
                catch (Exception ex) when (ex is InvalidOperationException or ElementNotAvailableException)
                {
                    // Not there yet.
                }
            });
            if (holds)
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"timed out after 15 s waiting for {what} in the drawer; last overlay close: {LastOverlayCloseReason()}");
    }

    /// <summary>The drawer and one of its rows.</summary>
    public async Task<AutomationElement> ShowDrawerRowAsync(Func<AutomationElement?> find, string what)
    {
        AutomationElement? row = null;
        await ShowDrawerAsync(() => (row = find()) is not null, what);
        return row!;
    }

    /// <summary>The drawer and a press on one of its buttons.</summary>
    public async Task InvokeInDrawerAsync(string automationId)
    {
        await ShowDrawerAsync(() => IsShown(automationId), automationId);
        Invoke(automationId);
    }

    /// <summary>
    /// Why the app last closed a drawer, card or sheet, as the app records it
    /// on the drawer button's HelpText; <c>none</c> when it has not closed one.
    /// </summary>
    public string LastOverlayCloseReason()
    {
        string reason = Find("DrawerButton")?.Current.HelpText ?? string.Empty;
        return reason.Length > 0 ? reason : "none";
    }

    /// <summary>Escape closes the drawer, as it does for the user; a drawer that is not open is left alone.</summary>
    public async Task HideDrawerAsync()
    {
        if (!IsShown("SessionDrawer"))
        {
            return;
        }

        await EscapeAsync();
        await WaitAsync(() => !IsShown("SessionDrawer"), TimeSpan.FromSeconds(10), "the drawer to close");
    }

    /// <summary>A session row of the drawer, by the session's name.</summary>
    public AutomationElement? DrawerSessionRow(string name) => FindAnywhere(new AndCondition(
        new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerSession"),
        new PropertyCondition(AutomationElement.NameProperty, name)));

    /// <summary>A saved layout's row in the drawer, by the layout's name.</summary>
    public AutomationElement? DrawerLayoutRow(string name) => FindAnywhere(new AndCondition(
        new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerLayoutRow"),
        new PropertyCondition(AutomationElement.NameProperty, $"{name} layout")));

    /// <summary>The drawer, a layout row's menu and one of its items (PLAN.md 4.5).</summary>
    public async Task DrawerLayoutMenuAsync(string name, string item)
    {
        AutomationElement row = await ShowDrawerRowAsync(() => DrawerLayoutRow(name), $"layout {name}");
        await OpenContextMenuAsync(row);
        Click(await WaitMenuItemAsync(item, TimeSpan.FromSeconds(5)));
    }

    /// <summary>≡ → Save Layout…, then the name typed into the field and Enter.</summary>
    public async Task SaveLayoutAsync(string name)
    {
        Invoke("TabMenuButton");
        Click(await WaitMenuItemAsync("Save Layout…", TimeSpan.FromSeconds(5)));
        await WaitAsync(() => IsShown("DrawerLayoutNameField"), TimeSpan.FromSeconds(10), "the layout name field");
        await WaitFocusAsync("DrawerLayoutNameField", "the layout name field's focus");
        await TypeIntoFocusAsync(name, enter: true);
    }

    /// <summary>A folder row of the drawer, by the folder's name.</summary>
    public AutomationElement? DrawerFolderRow(string name) => FindAnywhere(new AndCondition(
        new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerFolder"),
        new PropertyCondition(AutomationElement.NameProperty, name)));

    /// <summary>The drawer's rows, in order: folder headers are rows too.</summary>
    public AutomationElement[] DrawerRows()
    {
        AutomationElement? tree = Find("DrawerTree");
        return tree is null
            ? []
            : [.. tree.FindAll(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem)).Cast<AutomationElement>()];
    }

    /// <summary>Text inside a drawer row, e.g. "home 2" or "nas ⚡".</summary>
    public static string RowText(AutomationElement row) => string.Join(
        ' ',
        row.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
            .Cast<AutomationElement>()
            .Select(element => element.Current.Name)
            .Where(name => name.Length > 0));

    /// <summary>The drawer's ⋯ menu, then one of its items (New Folder…, Import…, Export…, Settings…).</summary>
    public async Task DrawerMoreAsync(string item)
    {
        await OpenDrawerMoreAsync();
        Invoke(item);
    }

    /// <summary>The drawer's ⋯ menu, open, its Settings item showing.</summary>
    public async Task OpenDrawerMoreAsync()
    {
        await InvokeInDrawerAsync("DrawerMore");
        await WaitAsync(() => IsShown("DrawerSettings"), TimeSpan.FromSeconds(5), "the drawer's ⋯ menu");
    }

    /// <summary>The drawer's ⋯ → Settings: the settings card.</summary>
    public async Task OpenSettingsAsync()
    {
        await DrawerMoreAsync("DrawerSettings");
        try
        {
            await WaitAsync(() => IsShown("SettingsCard"), TimeSpan.FromSeconds(10), "the settings card");
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"{ex.Message}; last overlay close: {LastOverlayCloseReason()}", ex);
        }
    }

    /// <summary>The drawer's Import…: the import sheet.</summary>
    public async Task OpenImportAsync()
    {
        await DrawerMoreAsync("DrawerImport");
        await WaitAsync(() => IsShown("ImportSheet"), TimeSpan.FromSeconds(10), "the import sheet");
    }

    /// <summary>The drawer's Export…: the export sheet.</summary>
    public async Task OpenExportAsync()
    {
        await DrawerMoreAsync("DrawerExport");
        await WaitAsync(() => IsShown("ExportSheet"), TimeSpan.FromSeconds(10), "the export sheet");
    }

    /// <summary>The rename field inside a folder row, while that row is renamed.</summary>
    public AutomationElement? DrawerFolderRenameField(string folder) => DrawerFolderRow(folder)?.FindFirst(
        TreeScope.Descendants,
        new PropertyCondition(AutomationElement.AutomationIdProperty, "DrawerFolderRenameField"));

    /// <summary>The drawer, a folder row's menu and one of its items.</summary>
    public async Task DrawerFolderMenuAsync(string folder, string item)
    {
        AutomationElement row = await ShowDrawerRowAsync(() => DrawerFolderRow(folder), $"folder {folder}");
        await OpenContextMenuAsync(row);
        Click(await WaitMenuItemAsync(item, TimeSpan.FromSeconds(5)));
    }

    /// <summary>The drawer, a session's Move To and one of its folders (`no folder` for none).</summary>
    public async Task MoveSavedToAsync(string name, string folder)
    {
        AutomationElement row = await ShowDrawerRowAsync(() => DrawerSessionRow(name), $"saved session {name}");
        await OpenContextMenuAsync(row);
        Expand(await WaitMenuItemAsync("Move To", TimeSpan.FromSeconds(5)));
        Click(await WaitMenuItemAsync(folder, TimeSpan.FromSeconds(5)));
    }

    /// <summary>The drawer, the session's row menu and one of its items.</summary>
    public async Task DrawerMenuAsync(string name, string item)
    {
        AutomationElement row = await ShowDrawerRowAsync(() => DrawerSessionRow(name), $"saved session {name}");
        await OpenContextMenuAsync(row);
        Click(await WaitMenuItemAsync(item, TimeSpan.FromSeconds(5)));
    }

    /// <summary>The drawer, the launch card's menu (its right-click) and one of its items (PLAN.md 3.15).</summary>
    public async Task DrawerLocalMenuAsync(string item)
    {
        AutomationElement row = await ShowDrawerRowAsync(() => Find("DrawerLaunch"), "the launch card");
        await OpenContextMenuAsync(row);
        Click(await WaitMenuItemAsync(item, TimeSpan.FromSeconds(5)));
    }

    /// <summary>Opens a saved session: the drawer, the row menu, Open.</summary>
    public Task OpenSavedAsync(string name) => DrawerMenuAsync(name, "Open");

    /// <summary>Opens a saved session in a new tab: the drawer, the row menu, Open in New Tab.</summary>
    public Task OpenSavedInNewTabAsync(string name) => DrawerMenuAsync(name, "Open in New Tab");

    /// <summary>Edits a saved session in the form: the drawer, the row menu, Edit…, then the form.</summary>
    public async Task EditSavedAsync(string name)
    {
        await DrawerMenuAsync(name, "Edit…");
        await WaitAsync(
            () => Find("FormName") is { } field &&
                ((ValuePattern)field.GetCurrentPattern(ValuePattern.Pattern)).Current.Value == name,
            TimeSpan.FromSeconds(10),
            $"the form to hold {name}");
    }

    /// <summary>Waits for a session in sessions.json (or for it to be gone), without any UI.</summary>
    public Task WaitSavedAsync(string name, bool present = true) =>
        WaitAsync(
            () =>
            {
                if (!File.Exists(SessionsPath))
                {
                    return !present;
                }

                try
                {
                    // Shared for everything, delete included: a poll that held
                    // the file would make the app's own replace fail.
                    using var stream = new FileStream(SessionsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var document = System.Text.Json.JsonDocument.Parse(stream);
                    bool found = document.RootElement.GetProperty("sessions").EnumerateArray().Any(
                        session => session.TryGetProperty("name", out System.Text.Json.JsonElement value) &&
                                   value.GetString() == name);
                    return found == present;
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or KeyNotFoundException)
                {
                    return false;
                }
            },
            TimeSpan.FromSeconds(10),
            present ? $"{name} to be saved" : $"{name} to be gone");
}
