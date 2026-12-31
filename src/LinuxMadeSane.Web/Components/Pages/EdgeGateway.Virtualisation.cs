// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text.Json;
using LinuxMadeSane.Application.Contracts.EdgeGateway;
using LinuxMadeSane.Web.Services.Virtualisation;
using Microsoft.AspNetCore.Components;

namespace LinuxMadeSane.Web.Components.Pages;

public partial class EdgeGateway
{
    [Inject] private GuestConnections GuestAccess { get; set; } = default!;
    private string guestFragment = "";
    private GuestServiceDraft? guestDraft;
    private EdgeGatewayRouteEditor? guestEditor;
    private string? confirmedGuestRoute;
    private bool EditingGuest => guestDraft != null && ReferenceEquals(guestEditor, routeEditor);

    private async Task ReadGuestDraftAsync()
    {
        guestFragment = new Uri(Navigation.Uri).Fragment;
        if (!guestFragment.StartsWith(GuestConnections.Fragment, StringComparison.Ordinal)) return;
        try { guestDraft = await GuestAccess.ResolveAsync(guestFragment, quickSetupCancellation.Token); }
        catch { userMessage = "The machine’s address or permissions changed, or this draft expired. Start again in Virtualisation."; }
    }

    private async Task PrepareGuestRouteAsync()
    {
        if (guestDraft == null || !CanCreateAppForDomain(draftDomain)) return;
        try
        {
            var draft = await GuestAccess.ResolveAsync(guestFragment, quickSetupCancellation.Token);
            await UseCloudflareDomain(draftDomain, guest: draft);
        }
        catch { userMessage = "Could not open this draft. Check the machine’s address and start again in Virtualisation."; }
    }

    // Bind confirmation to the exact editor values. Do not let a late edit
    // change what is checked or published during asynchronous DNS review.
    private bool GuestRouteConfirmed
    {
        get => confirmedGuestRoute != null && confirmedGuestRoute == JsonSerializer.Serialize(routeEditor);
        set => confirmedGuestRoute = value ? JsonSerializer.Serialize(routeEditor) : null;
    }

    private async Task PublishGuestRouteAsync()
    {
        if (!GuestRouteConfirmed || guestDraft == null)
            throw new InvalidOperationException("Confirm the destination and public hostname before publishing.");
        var editor = JsonSerializer.Deserialize<EdgeGatewayRouteEditor>(confirmedGuestRoute!)!;
        guestDraft.Validate(editor);
        if (dashboard?.Cloudflare.HasSavedToken != true)
            throw new InvalidOperationException("Set up Cloudflare first. No service has been published.");
        var token = quickSetupCancellation.Token;
        var draft = await GuestAccess.ResolveAsync(guestFragment, token);
        if (draft != guestDraft) throw new InvalidOperationException("This draft changed. Start again in Virtualisation.");
        if (!editor.Notes.Split('\n').Any(line => line.Trim() == draft.Marker))
            editor.Notes = $"{draft.Marker}\n{editor.Notes}".Trim();
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(5) };
        var probe = await ProbeRouteTargetAsync(client, editor.TargetHost, editor.TargetPort, editor.TargetScheme);
        if (!probe.Success)
            throw new InvalidOperationException("Edge Gateway could not reach the service. Check the address, certificate and port. If blocked, allow only this gateway to reach the selected TCP port.");
        var mapping = await EdgeGatewayService.InspectRouteMappingAsync(editor, token);
        if (mapping.HasConflict)
            throw new InvalidOperationException("This hostname already has a service. Choose an unused hostname.");
        await GuestAccess.ResolveAsync(guestFragment, token);
        var result = await EdgeGatewayService.SaveAndPublishRouteAsync(editor, mapping.ReviewToken, false, token);
        if (!result.Success) throw new InvalidOperationException(result.Summary);
        GuestAccess.Discard(guestFragment);
        guestDraft = null;
        guestEditor = null;
        confirmedGuestRoute = null;
        showRouteModal = false;
        userMessage = result.Summary;
        SelectEdgeGatewayTab(PublishedAppsTabValue);
        await LoadAsync();
    }
}
