// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace LinuxMadeSane.Web.Components.Ui;

public partial class MidnightCommander : IAsyncDisposable
{
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Parameter, EditorRequired] public HostFileBrowserWorkspace Left { get; set; } = default!;
    [Parameter, EditorRequired] public HostFileBrowserWorkspace Right { get; set; } = default!;
    [Parameter] public EventCallback OnExit { get; set; }
    [Parameter] public EventCallback<Guid> TransferQueued { get; set; }
    [Parameter] public string TransferStatus { get; set; } = "";
    [Parameter] public string ActionsUrl { get; set; } = "";
    [Parameter] public bool CanCancel { get; set; }
    [Parameter] public EventCallback OnCancel { get; set; }

    private static readonly string[] Menus = ["Left", "File", "Command", "Options", "Right"];
    private static readonly string[] Labels = ["Help", "Menu", "View", "Edit", "Copy", "RenMov", "Mkdir", "Delete", "PullDn", "Quit"];
    private static readonly string[] Keys = ["help", "user", "view", "edit", "copy", "move", "new", "delete", "menu", "exit"];
    private static readonly string[] Hints = [
        "Keyboard and mouse help", "Quick actions", "View file read-only", "Edit file in LMS",
        "Copy to the opposite pane", "Move to the opposite pane. Shift+F6 renames",
        "Create a folder", "Review deletion", "Open the menu bar", "Return to LMS split view"
    ];
    private readonly CommanderPanel[] panes = [new(), new()];
    private HostFileBrowserWorkspace Host(int side) => (side == 1) ^ swapped ? Right : Left;
    private CommanderPanel Panel(int side) => panes[swapped ? 1 - side : side];
    private HostFileBrowserWorkspace Source => Host(active);
    private HostFileBrowserWorkspace Other => Host(1 - active);
    private CommanderPanel Current => Panel(active);
    private int active, menu = -1;
    private bool swapped, help, disposed, executing, overlay;
    private string? prompt, focus = "pane";
    private string input = "", notice = "";
    private ElementReference root;
    private IJSObjectReference? module;
    private DotNetObjectReference<MidnightCommander>? reference;
    private sealed record Pending(bool Move, Guid? FromHost, string From, Guid? ToHost, string To, SftpItem[] Items);
    private bool showTransfer;
    private Pending? pending;
    private string? transferError;

    private sealed record Entry(string Id, string Title, string Key = "");
    private Entry[] Commands(int id) => id switch
    {
        0 or 4 => [new("name", "Sort by name"), new("size", "Sort by size"), new("time", "Sort by modified"),
            new("brief", Panel(id / 4).Brief ? "Full listing" : "Brief listing"), new("cd","Change directory","Alt+C"),
            new("home","Home directory"), new("refresh", "Reread", "Ctrl+R")],
        1 => [new("view","View","F3"),new("edit","Edit","F4"),new("copy","Copy","F5"),new("move","Move","F6"),
            new("rename","Rename","Shift+F6"),new("new","Make directory","F7"),new("delete","Delete","F8"),
            new("mark","Select group","+"),new("unmark","Unselect group","−"),new("invert","Invert selection","*")],
        2 => [new("filter","Filter names","/"),new("cd","Change directory","Alt+C"),new("swap","Swap panels","Ctrl+U"),
            new("measure","Directory size","Ctrl+Space"),new("refresh","Reread","Ctrl+R"),new("jobs","File actions")],
        3 => [new("hidden", Current.ShowHidden ? "Hide dot files" : "Show dot files","Alt+."),
            new("brief",Current.Brief ? "Full listing" : "Brief listing"),new("help","Keyboard help","F1"),new("exit","Return to split view","F10")],
        _ => [new("home","Home directory"),new("cd","Change directory"),new("filter","Filter names"),
            new("measure","Directory size"),new("rename","Rename"),new("jobs","File actions")]
    };

    protected override void OnInitialized()
    {
        Left.CommanderChanged += Changed;
        Right.CommanderChanged += Changed;
    }

    private void Changed()
    {
        if (disposed) return;
        var next = Left.CommanderOverlay || Right.CommanderOverlay;
        if (overlay != next) focus = next ? "overlay" : "pane";
        overlay = next;
        StateHasChanged();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (disposed) return;
        try
        {
            if (firstRender)
            {
                module = await JS.InvokeAsync<IJSObjectReference>("import", "./scripts/midnight-commander.js");
                if (disposed) { await module.DisposeAsync(); return; }
                reference = DotNetObjectReference.Create(this);
                await module.InvokeVoidAsync("attach", root, reference);
            }
            if (module is not null && focus is { } target && (!overlay || target == "overlay"))
            {
                focus = null;
                await module.InvokeVoidAsync("focus", root, target);
            }
        }
        catch (JSDisconnectedException) { }
        catch (JSException) when (!disposed && firstRender)
        {
            notice = "Keyboard shortcuts could not load. Use the on-screen buttons or return to split view.";
            StateHasChanged();
        }
    }

    private void Sync(int side, string? sort = null, bool toggleHidden = false, string? filter = null)
    {
        var host = Host(side);
        Panel(side).Update(host.BrowsedPath, host.CommanderCanGoUp, host.CommanderItems,
            host.CommanderSizes, sort, toggleHidden, filter);
    }

    private void Activate(int side)
    {
        if (!CanCancel) showTransfer = false;
        active = side;
        menu = -1;
        prompt = null;
        notice = "";
        focus = "pane";
    }

    private void Point(int side, int index, bool mark = false)
    {
        Activate(side);
        Current.Point(index);
        if (mark) Current.Mark(0);
    }

    private void ShowMenu(int id)
    {
        menu = menu == id ? -1 : id;
        help = false;
        prompt = null;
        focus = menu < 0 ? "pane" : "menu";
    }

    private void Prompt(string kind)
    {
        prompt = kind;
        input = kind switch { "cd" => Source.BrowsedPath, "filter" => Current.Filter, _ => "*" };
        focus = "input";
    }

    private async Task Submit()
    {
        var kind = prompt;
        Activate(active);
        if (kind == "cd") await Run("goto");
        else if (kind == "filter") Sync(active, filter:input);
        else if (kind is "mark" or "unmark" && input.Length > 0) Current.MarkGroup(kind, input);
    }

    [JSInvokable]
    public async Task Key(string key, int page)
    {
        if (disposed || overlay || pending is not null || executing) return;
        if (key == "escape")
        {
            if (prompt is null && menu < 0 && !help)
            {
                if (Current.Filter.Length != 0) Sync(active, filter:"");
                else Current.MarkGroup("unmark");
            }
            help = false;
            Activate(active);
        }
        else if (key == "nextMenu" || key == "previousMenu")
        {
            ShowMenu((Math.Max(0,menu) + (key == "nextMenu" ? 1 : 4)) % 5);
        }
        else if (prompt is null && !help)
        {
            if (int.TryParse(key, out var n) && n >= 1 && n <= 10) await Run(Keys[n-1]);
            else await Run(key, page);
        }
        if (!disposed) StateHasChanged();
    }

    private async Task Run(string action, int page = 1)
    {
        if (disposed || executing || overlay || pending is not null) return;
        Activate(menu is 0 or 4 ? menu / 4 : active);
        if (action == "exit") { await OnExit.InvokeAsync(); return; }
        if (action == "menu") { ShowMenu(0); return; }
        if (action == "user") { ShowMenu(5); return; }
        if (action == "help") { help = !help; focus = help ? "help" : "pane"; return; }
        if (action == "switch") { Activate(1-active); return; }
        if (action == "swap") { swapped = !swapped; Activate(1-active); return; }
        if (!Source.CommanderReady) { notice = "Wait for this pane to finish loading."; return; }

        var p = Current;
        switch (action)
        {
            case "next": p.Point(p.Index+1); return;
            case "prev": p.Point(p.Index-1); return;
            case "pgdn": p.Point(p.Index+page); return;
            case "pgup": p.Point(p.Index-page); return;
            case "first": p.Point(0); return;
            case "last": p.Point(p.Count-1); return;
            case "tag": p.Mark(1); return;
            case "tagUp": p.Mark(-1); return;
            case "invert": p.MarkGroup(action); return;
            case "clear": p.MarkGroup("unmark"); return;
            case "hidden": Sync(active,toggleHidden:true); return;
            case "brief": p.Brief = !p.Brief; return;
            case "name" or "size" or "time": Sync(active,sort:action); return;
            case "mark" or "unmark" or "cd" or "filter": Prompt(action); return;
            case "open" when p.Parent: action = "up"; break;
            case "view" or "edit" when p.Current is null or { ItemType: SftpItemType.Folder }:
                notice = "Highlight a file to view or edit it."; return;
            case "measure":
                if (p.Current is not { ItemType: SftpItemType.Folder, LinkTarget.Length: 0 })
                { notice = "Highlight a directory to calculate its size."; return; }
                action = "size"; break;
            case "goto": action = "cd"; break;
        }
        var targets = action is "move" or "copy" or "delete" ? p.Targets() : [];
        if ((action is "move" or "copy" or "delete" && targets.Length == 0) || (action == "rename" && p.Current is null))
        { notice = "Highlight or mark an entry first."; return; }
        if (action is "move" or "copy")
        {
            if (!Other.CommanderReady) { notice = "Connect the opposite pane first."; return; }
            if (CanCancel) { notice = "Wait for the current transfer or cancel it first."; return; }
            if (Source.BrowsedHostId == Other.BrowsedHostId && Source.BrowsedPath == Other.BrowsedPath)
            { notice = "Choose a different folder in the other pane. Shift+F6 renames in place."; return; }
            pending = new(action=="move", Source.BrowsedHostId, Source.BrowsedPath, Other.BrowsedHostId, Other.BrowsedPath, targets);
            transferError = null;
            focus = "review";
            return;
        }
        // A size walk can take minutes. Keep navigation available so the
        // normal workspace can cancel it as soon as the user changes folder.
        var exclusive = action != "size";
        if (exclusive) executing = true;
        try { await Source.CommanderActionAsync(action, p.Current, targets, input); }
        catch (Exception ex) { notice = ex.Message; }
        finally { if (exclusive) executing = false; }
    }

    private Task Favourite(string path)
    {
        input = path;
        return Run("goto");
    }

    private void DismissTransfer() { pending = null; focus = "pane"; }
    private async Task ConfirmTransfer()
    {
        if (pending is not { } request) return;
        Guid job;
        try
        {
            if (request.FromHost != Source.BrowsedHostId || request.ToHost != Other.BrowsedHostId ||
                request.From != Source.BrowsedPath || request.To != Other.BrowsedPath)
                throw new InvalidOperationException("The destination or source changed. Select the files again.");
            job = Source.QueueCommanderTransfer(Other, request.Move, request.Items);
        }
        catch (Exception ex) { transferError = ex.Message; return; }
        DismissTransfer();
        Current.MarkGroup("unmark");
        showTransfer = true;
        await TransferQueued.InvokeAsync(job);
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        Left.CommanderChanged -= Changed;
        Right.CommanderChanged -= Changed;
        reference?.Dispose();
        if (module is null) return;
        try
        {
            await module.InvokeVoidAsync("detach", root);
            await module.DisposeAsync();
        }
        catch (JSDisconnectedException) { }
    }
}
