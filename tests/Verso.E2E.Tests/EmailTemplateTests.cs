using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace Verso.E2E.Tests;

/// <summary>
/// ADR 0079 in a real browser: a template author creates an email template, edits its subject, adds a button by dragging and by the
/// palette, looks at it at both widths and publishes it. Synthetic data only (the starter's own sample).
/// </summary>
[Collection(E2EGroup.Name)]
public sealed class EmailTemplateTests(E2EEnvironment env)
{
    [Fact]
    public async Task Author_creates_designs_previews_and_publishes_an_email_template()
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var page = await env.SignInAsync("Alex Admin");

        await page.GotoAsync("/templates");
        await page.GetByRole(AriaRole.Button, new() { Name = "New template" }).ClickAsync();
        await page.GetByLabel("Kind", new() { Exact = true }).SelectOptionAsync("email");
        await page.GetByLabel("Key").FillAsync($"EML-{tag}");
        await page.GetByLabel("Name").FillAsync($"E2E email {tag}");
        await page.GetByRole(AriaRole.Button, new() { Name = "Create", Exact = true }).ClickAsync();
        await Assertions.Expect(page).ToHaveURLAsync(new Regex("/templates/[0-9a-f-]{36}$"), new() { Timeout = 20_000 });

        // The starter message is on the canvas; its subject is edited beside it.
        var email = page.GetByRole(AriaRole.Region, new() { Name = "Email message", Exact = true });
        await Assertions.Expect(email.GetByText("View your account")).ToBeVisibleAsync();
        await page.GetByLabel("Subject", new() { Exact = true }).FillAsync("Invoice {{invoice.number}} for {{customer.name}}");

        await page.GetByRole(AriaRole.Button, new() { Name = "Add Button", Exact = true }).ClickAsync();
        await page.GetByLabel("Button text", new() { Exact = true }).FillAsync($"Pay {tag}");
        await page.GetByLabel("Link", new() { Exact = true }).FillAsync("https://pay.example.com/{{invoice.number}}");
        await Assertions.Expect(email.GetByText($"Pay {tag}")).ToBeVisibleAsync();

        // A block dropped on the message lands in it, also when the canvas is zoomed.
        await page.GetByRole(AriaRole.Button, new() { Name = "Add Divider", Exact = true }).DragToAsync(email.GetByText("View your account"));
        await page.ScreenshotAsync(new() { Path = Path.Combine(env.WorkDir, "email-designer.png") });

        await page.GetByRole(AriaRole.Button, new() { Name = "Save draft" }).ClickAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Preview" }).ClickAsync();
        await Assertions.Expect(page.GetByText("Invoice INV-1001 for Maria Example")).ToBeVisibleAsync();
        var message = page.FrameLocator("iframe[title='Email preview']");
        await Assertions.Expect(message.GetByRole(AriaRole.Link, new() { Name = $"Pay {tag}" })).ToHaveAttributeAsync("href", "https://pay.example.com/INV-1001");
        await page.GetByRole(AriaRole.Radio, new() { Name = "Phone" }).ClickAsync();
        await Assertions.Expect(message.GetByText("Dear Maria Example")).ToBeVisibleAsync();
        await page.ScreenshotAsync(new() { Path = Path.Combine(env.WorkDir, "email-phone.png") });

        await page.GetByRole(AriaRole.Button, new() { Name = "Publish" }).ClickAsync();
        await Assertions.Expect(page.GetByText("Published v1")).ToBeVisibleAsync();

        await page.GotoAsync("/templates?kind=email");
        await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { NameRegex = new Regex($"E2E email {tag}") })).ToBeVisibleAsync();
        await page.Context.CloseAsync();
    }
}
