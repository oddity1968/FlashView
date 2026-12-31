using System.Xml.Linq;

namespace FlashView.Organizer;

/// <summary>
/// Reads and writes standard Adobe Lightroom / Bridge / digiKam compatible XMP sidecar files
/// (.xmp) for non-destructive ratings, color labels, pick status, and keyword tags.
/// Never modifies original photo bytes.
/// </summary>
public static class XmpSidecarService
{
    private static readonly XNamespace NsX = "adobe:ns:meta/";
    private static readonly XNamespace NsRdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace NsXmp = "http://ns.adobe.com/xap/1.0/";
    private static readonly XNamespace NsDc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace NsFv = "http://flashview.app/ns/1.0/";

    public static string GetSidecarPath(string mediaPath) =>
        Path.ChangeExtension(mediaPath, ".xmp");

    public static bool TryReadIntoItem(OrganizerItem item)
    {
        string p1 = item.Path + ".xmp";
        string p2 = GetSidecarPath(item.Path);
        string? xmpPath = File.Exists(p1) ? p1 : (File.Exists(p2) ? p2 : null);
        if (xmpPath is null) return false;

        try
        {
            var doc = XDocument.Load(xmpPath);
            var desc = doc.Descendants(NsRdf + "Description").FirstOrDefault();
            if (desc is null) return false;

            string? ratingStr = desc.Attribute(NsXmp + "Rating")?.Value ?? desc.Element(NsXmp + "Rating")?.Value;
            if (int.TryParse(ratingStr, out int r))
                item.Rating = Math.Clamp(r, 0, 5);

            string? labelStr = desc.Attribute(NsXmp + "Label")?.Value ?? desc.Element(NsXmp + "Label")?.Value;
            if (!string.IsNullOrWhiteSpace(labelStr) && Enum.TryParse<ColorLabel>(labelStr, true, out var lbl))
                item.ColorLabel = lbl;

            string? pickStr = desc.Attribute(NsFv + "PickStatus")?.Value ?? desc.Element(NsFv + "PickStatus")?.Value;
            if (!string.IsNullOrWhiteSpace(pickStr) && Enum.TryParse<PickStatus>(pickStr, true, out var ps))
                item.PickStatus = ps;

            var subjectBag = desc.Element(NsDc + "subject")?.Element(NsRdf + "Bag");
            if (subjectBag is not null)
            {
                var tags = subjectBag.Elements(NsRdf + "li")
                    .Select(e => e.Value.Trim())
                    .Where(s => !string.IsNullOrEmpty(s))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (tags.Count > 0)
                    item.Tags = tags;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string WriteSidecar(OrganizerItem item)
    {
        string sidecarPath = GetSidecarPath(item.Path);
        var desc = new XElement(NsRdf + "Description",
            new XAttribute(NsRdf + "about", ""),
            new XAttribute(XNamespace.Xmlns + "xmp", NsXmp.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "dc", NsDc.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "fv", NsFv.NamespaceName),
            new XAttribute(NsXmp + "Rating", item.Rating),
            new XAttribute(NsFv + "PickStatus", item.PickStatus.ToString()));

        if (item.ColorLabel != ColorLabel.None)
            desc.Add(new XAttribute(NsXmp + "Label", item.ColorLabel.ToString()));

        if (item.Tags.Count > 0)
        {
            var bag = new XElement(NsRdf + "Bag",
                item.Tags.Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(t => new XElement(NsRdf + "li", t)));
            desc.Add(new XElement(NsDc + "subject", bag));
        }

        var doc = new XDocument(
            new XElement(NsX + "xmpmeta",
                new XAttribute(XNamespace.Xmlns + "x", NsX.NamespaceName),
                new XElement(NsRdf + "RDF",
                    new XAttribute(XNamespace.Xmlns + "rdf", NsRdf.NamespaceName),
                    desc)));

        doc.Save(sidecarPath);
        if (!item.CompanionPaths.Contains(sidecarPath, StringComparer.OrdinalIgnoreCase))
            item.CompanionPaths.Add(sidecarPath);
        return sidecarPath;
    }

    public static int ExportBatch(IEnumerable<OrganizerItem> items)
    {
        int written = 0;
        foreach (var it in items)
        {
            if (it.Rating > 0 || it.PickStatus != PickStatus.Unflagged || it.ColorLabel != ColorLabel.None || it.Tags.Count > 0)
            {
                try
                {
                    WriteSidecar(it);
                    written++;
                }
                catch { }
            }
        }
        return written;
    }
}
