using System.Text;
using System.Xml;
using Mapvolt.Engine;
using Microsoft.AspNetCore.Http;

namespace Mapvolt.Protocols.Wfs;

/// <summary>
/// A request that ends with a code and locator of OGC 06-121r3, table 25, or OGC 09-025r2, table 3: a mistake of the
/// client, or a row that cannot be written.
/// </summary>
internal sealed class WfsException(string code, string? locator, string message) : Exception(message)
{
    public const string MissingParameterValue = "MissingParameterValue";
    public const string InvalidParameterValue = "InvalidParameterValue";
    public const string OperationNotSupported = "OperationNotSupported";
    public const string OptionNotSupported = "OptionNotSupported";
    public const string VersionNegotiationFailed = "VersionNegotiationFailed";
    public const string NoApplicableCode = "NoApplicableCode";
    public const string OperationProcessingFailed = "OperationProcessingFailed";
    public const string OperationParsingFailed = "OperationParsingFailed";

    public string Code { get; } = code;
    public string? Locator { get; } = locator;

    /// <summary>
    /// The status of HTTP, from table D.2 of OGC 09-025r2. 401 and 403 only for the client of a request and the check
    /// of names, never from the kind of another error.
    /// </summary>
    public int Status { get; init; } =
        code == OperationProcessingFailed ? StatusCodes.Status500InternalServerError : StatusCodes.Status400BadRequest;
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
