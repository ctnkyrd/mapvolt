using System.Text;
using System.Xml;
using Mapvolt.Engine;

namespace Mapvolt.Protocols.Wfs;

/// <summary>A mistake of the client, with the code and locator of OGC 06-121r3, table 25. Always status 400.</summary>
internal sealed class WfsException(string code, string? locator, string message) : Exception(message)
{
    public const string MissingParameterValue = "MissingParameterValue";
    public const string InvalidParameterValue = "InvalidParameterValue";
    public const string OperationNotSupported = "OperationNotSupported";
    public const string OptionNotSupported = "OptionNotSupported";
    public const string VersionNegotiationFailed = "VersionNegotiationFailed";
    public const string NoApplicableCode = "NoApplicableCode";

    public string Code { get; } = code;
    public string? Locator { get; } = locator;
}

/// <summary>Errors as a client of WFS expects them. Clients search the text, so the prefix is part of the contract.</summary>
internal static class OwsExceptionReport
{
    public const string Namespace = "http://www.opengis.net/ows/1.1";
    private const string Instance = "http://www.w3.org/2001/XMLSchema-instance";

    public static byte[] Write(string code, string? locator, string message)
    {
        using var buffer = new MemoryStream();
        using (var xml = XmlWriter.Create(buffer, new XmlWriterSettings { Encoding = new UTF8Encoding(false) }))
        {
            xml.WriteStartDocument();
            xml.WriteStartElement("ows", "ExceptionReport", Namespace);
            xml.WriteAttributeString("version", "2.0.0");
            xml.WriteAttributeString(
                "xsi",
                "schemaLocation",
                Instance,
                $"{Namespace} http://schemas.opengis.net/ows/1.1.0/owsExceptionReport.xsd"
            );
            xml.WriteStartElement("ows", "Exception", Namespace);
            xml.WriteAttributeString("exceptionCode", code);
            if (locator is not null)
            {
                xml.WriteAttributeString("locator", RequestText.ForXml(locator));
            }
            xml.WriteElementString("ows", "ExceptionText", Namespace, RequestText.ForXml(message));
            xml.WriteEndElement();
            xml.WriteEndElement();
        }
        return buffer.ToArray();
    }
}
