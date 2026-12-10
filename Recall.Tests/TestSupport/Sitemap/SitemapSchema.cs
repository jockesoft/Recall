using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;

namespace Recall.Tests.TestSupport.Sitemap;

/// <summary>
/// Validates a sitemap against the sitemap protocol's own schema, version 0.9:
/// <c>sitemap.xsd</c> beside this file, as published at
/// https://www.sitemaps.org/schemas/sitemap/0.9/sitemap.xsd (fetched 2026-12-10,
/// "Last Modifed 2008-03-26"; sitemaps.org content is CC BY-SA 2.5). Embedded,
/// so a test run needs no network.
/// </summary>
public static class SitemapSchema
{
    private static readonly Lazy<XmlSchemaSet> Schemas = new(Load);

    /// <summary>Every validation error and warning in <paramref name="xml"/>; empty when it is a valid sitemap.</summary>
    public static IReadOnlyList<string> Problems(string xml)
    {
        var problems = new List<string>();

        XDocument document;
        try
        {
            document = XDocument.Parse(xml);
        }
        catch (XmlException ex)
        {
            return [$"Not well-formed XML: {ex.Message}"];
        }

        document.Validate(Schemas.Value, (_, e) => problems.Add($"{e.Severity}: {e.Message}"));
        return problems;
    }

    private static XmlSchemaSet Load()
    {
        using var stream = typeof(SitemapSchema).Assembly.GetManifestResourceStream("Recall.Tests.Sitemap.sitemap.xsd")
                           ?? throw new InvalidOperationException("The embedded sitemap.xsd is missing.");
        using var reader = XmlReader.Create(stream);

        var set = new XmlSchemaSet();
        set.Add(null, reader);
        set.Compile();
        return set;
    }
}
