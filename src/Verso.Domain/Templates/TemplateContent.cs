namespace Verso.Domain.Templates;

/// <summary>Page size and margins for a template version. MVP supports A4 only.</summary>
public sealed record PageSettings(
    string Size,
    string Orientation,
    decimal MarginTopMm,
    decimal MarginRightMm,
    decimal MarginBottomMm,
    decimal MarginLeftMm)
{
    public static PageSettings DefaultA4 { get; } = new("A4", "portrait", 18, 16, 18, 16);
}

/// <summary>
/// The editable content of a template version. JSON parts are stored as text; their structure is
/// validated by the application layer (layout model details arrive with the renderer in M3).
/// </summary>
public sealed record TemplateContent(PageSettings PageSettings, string Layout, string DataSchema, string SampleData)
{
    // EF Core materialises this complex type through here (it can't bind the nested PageSettings parameter).
    private TemplateContent() : this(PageSettings.DefaultA4, "", "", "") { }

    public static TemplateContent Empty { get; } = new(
        PageSettings.DefaultA4,
        Layout: """{"layoutSchemaVersion":1}""",
        DataSchema: """{"type":"object"}""",
        SampleData: "{}");

    /// <summary>What a new email template starts with (ADR 0079): a greeting, a button and a footer over synthetic data. Page settings aren't used by emails.</summary>
    public static TemplateContent EmailStarter { get; } = new(
        PageSettings.DefaultA4,
        Layout: """
            {"emailSchemaVersion":1,"subject":"Invoice {{invoice.number}}","previewText":"Your invoice is ready","theme":{"accent":"#1A3442","background":"#F2F4F6","font":"sans","language":"en","darkMode":true},"blocks":[
            {"id":"heading","type":"text","props":{"text":"Your invoice is ready","style":{"fontSizePt":17,"bold":true}}},
            {"id":"message","type":"text","spaceBeforeMm":4,"props":{"text":"Dear {{customer.name}},\n\nYour invoice {{invoice.number}} is attached."}},
            {"id":"button","type":"button","spaceBeforeMm":6,"props":{"label":"View your account","link":"https://www.example.com/account"}},
            {"id":"line","type":"divider","spaceBeforeMm":8,"props":{}},
            {"id":"footer","type":"text","spaceBeforeMm":3,"props":{"text":"Example Bank Ltd, 1 Example Street, Nicosia","style":{"fontSizePt":9}}}
            ]}
            """,
        DataSchema: """{"type":"object","properties":{"customer":{"type":"object","properties":{"name":{"type":"string"}}},"invoice":{"type":"object","properties":{"number":{"type":"string"}}}}}""",
        SampleData: """{"customer":{"name":"Maria Example"},"invoice":{"number":"INV-1001"}}""");
}
