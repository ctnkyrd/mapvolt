using System.Text;
using System.Xml;
using Mapvolt.Core;
using Mapvolt.Engine;

namespace Mapvolt.Protocols.Wms;

/// <summary>Errors as a client of WMS expects them.</summary>
internal static class ServiceExceptionReport
{
    /// <summary>
    /// OGC 06-042, E.2 and OGC 01-068r3, 6.7. No charset parameter: QGIS compares the whole header with
    /// "text/xml" and shows our text only if they are equal. The encoding is in the XML declaration.
    /// </summary>
    public static string ContentType(WmsVersion version) =>
        version == WmsVersion.V130 ? "text/xml" : "application/vnd.ogc.se_xml";

    /// <summary>The table of codes in section 13. Null: the standards have no code for it.</summary>
    public static string? Code(ErrorKind kind, WmsVersion version) =>
        kind switch
        {
            ErrorKind.MissingParameter => "MissingParameterValue",
            ErrorKind.InvalidParameter or ErrorKind.LimitReached => "InvalidParameterValue",
            ErrorKind.UnknownLayer => "LayerNotDefined",
            ErrorKind.UnknownStyle => "StyleNotDefined",
            ErrorKind.UnknownCrs => version == WmsVersion.V130 ? "InvalidCRS" : "InvalidSRS",
            ErrorKind.UnknownFormat => "InvalidFormat",
            ErrorKind.UnsupportedOperation => "OperationNotSupported",
            _ => null,
        };

    public static byte[] Write(WmsVersion version, string? code, string message)
    {
        using var buffer = new MemoryStream();
        using (var xml = XmlWriter.Create(buffer, new XmlWriterSettings { Encoding = new UTF8Encoding(false) }))
        {
            xml.WriteStartDocument();
            if (version == WmsVersion.V130)
            {
                const string Ogc = "http://www.opengis.net/ogc";
                xml.WriteStartElement("ServiceExceptionReport", Ogc);
                xml.WriteAttributeString("version", "1.3.0");
                xml.WriteAttributeString(
                    "xsi",
                    "schemaLocation",
                    XmlNames.Instance,
                    $"{Ogc} http://schemas.opengis.net/wms/1.3.0/exceptions_1_3_0.xsd"
                );
            }
            else
            {
                xml.WriteDocType(
                    "ServiceExceptionReport",
                    null,
                    "http://schemas.opengis.net/wms/1.1.1/exception_1_1_1.dtd",
                    null
                );
                xml.WriteStartElement("ServiceExceptionReport");
                xml.WriteAttributeString("version", "1.1.1");
            }
            xml.WriteStartElement("ServiceException", version == WmsVersion.V130 ? "http://www.opengis.net/ogc" : "");
            if (code is not null)
            {
                xml.WriteAttributeString("code", code);
            }
            xml.WriteString(RequestText.ForXml(message));
            xml.WriteEndElement();
            xml.WriteEndElement();
        }
        return buffer.ToArray();
    }
}

internal static class XmlNames
{
    public const string Instance = "http://www.w3.org/2001/XMLSchema-instance";
    public const string XLink = "http://www.w3.org/1999/xlink";
}
