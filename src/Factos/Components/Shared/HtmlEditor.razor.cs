using System.Net;
using Factos.Domain;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Factos.Components.Shared;

public sealed partial class HtmlEditor(IJSRuntime js) : IAsyncDisposable
{
    private const long MaxBytes = 1024 * 1024;

    // execCommand names; labels are translated when shown.
    private static readonly (string Command, string Icon, string Label)[] Commands =
    [
        ("bold", "<b>B</b>", "Gras"),
        ("italic", "<i>I</i>", "Italique"),
        ("underline", "<u>U</u>", "Souligné"),
        ("insertUnorderedList", "•&nbsp;—", "Liste à puces"),
    ];

    /// The initial content; read the edited one with GetHtmlAsync.
    [Parameter, EditorRequired] public string Html { get; set; } = "";
    [Parameter, EditorRequired] public string Label { get; set; } = "";

    private ElementReference field; // the frame, or the source's text area
    private IJSObjectReference? module;
    private string html = "";
    private bool source;

    // Same font and colours as the e-mail (DocumentMailer.Html), whatever the UI theme.
    private string Document => $"""
        <!DOCTYPE html><body contenteditable="true" role="textbox" aria-multiline="true" aria-label="{WebUtility.HtmlEncode(Label)}" style="margin:0;padding:12px;min-height:12rem;box-sizing:border-box;font-family:Arial,Helvetica,sans-serif;line-height:1.5;color:#333;background:#fff">{html}</body>
        """;

    protected override void OnInitialized() => html = Html;

    /// The current content; empty when nothing is visible.
    public async Task<string> GetHtmlAsync()
    {
        // Streamed: a binding or plain interop result over 32 KB (text pasted from Word) would end the circuit.
        IJSObjectReference editor = await ModuleAsync();
        await using IJSStreamReference content = await editor.InvokeAsync<IJSStreamReference>("read", field);
        if (content.Length > MaxBytes)
            throw new SalesException(Loc.T("Le message est trop volumineux (1 Mo au maximum)."));
        await using Stream stream = await content.OpenReadStreamAsync(MaxBytes);
        using StreamReader reader = new(stream);
        return await reader.ReadToEndAsync();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (module is not null)
                await module.DisposeAsync();
        }
        catch (JSDisconnectedException) { } // The tab was closed: nothing left to release.
    }

    private async Task FormatAsync(string command)
        => await (await ModuleAsync()).InvokeVoidAsync("format", field, command);

    private async Task ToggleSourceAsync()
    {
        html = await GetHtmlAsync();
        source = !source;
    }

    private async Task<IJSObjectReference> ModuleAsync()
        => module ??= await js.InvokeAsync<IJSObjectReference>("import", "./Components/Shared/HtmlEditor.razor.js");
}
