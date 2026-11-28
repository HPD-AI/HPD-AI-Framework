#nullable enable

using System.Text;
using System.Xml;

namespace HPD.Audio.Carriers.Twilio;

/// <summary>Writes the two TwiML documents the carrier answers with, unindented and escaped by <see cref="XmlWriter"/>.</summary>
internal static class TwilioTwiml
{
    private static readonly XmlWriterSettings Settings = new()
    {
        Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        Indent = false,
        OmitXmlDeclaration = false,
        NewLineHandling = NewLineHandling.Entitize
    };

    /// <summary>
    /// <c>&lt;Response&gt;&lt;Connect&gt;&lt;Stream url="..."&gt;&lt;Parameter name="..." value="..."/&gt;...&lt;/Stream&gt;&lt;/Connect&gt;&lt;/Response&gt;</c>,
    /// with nothing after <c>&lt;/Connect&gt;</c>, so the call ends when the stream does.
    /// </summary>
    public static string Connect(string streamUrl, IEnumerable<KeyValuePair<string, string>> parameters) =>
        Write(writer =>
        {
            writer.WriteStartElement("Connect");
            writer.WriteStartElement("Stream");
            writer.WriteAttributeString("url", streamUrl);
            foreach ((string name, string value) in parameters)
            {
                writer.WriteStartElement("Parameter");
                writer.WriteAttributeString("name", name);
                writer.WriteAttributeString("value", value);
                writer.WriteEndElement();
            }

            writer.WriteEndElement();
            writer.WriteEndElement();
        });

    /// <summary><c>&lt;Response&gt;&lt;Reject reason="busy|rejected"/&gt;&lt;/Response&gt;</c>.</summary>
    public static string Reject(CarrierRejectReason reason) =>
        Write(writer =>
        {
            writer.WriteStartElement("Reject");
            writer.WriteAttributeString("reason", reason == CarrierRejectReason.Busy ? "busy" : "rejected");
            writer.WriteEndElement();
        });

    private static string Write(Action<XmlWriter> body)
    {
        using var stream = new MemoryStream();
        using (XmlWriter writer = XmlWriter.Create(stream, Settings))
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("Response");
            body(writer);
            writer.WriteEndElement();
            writer.WriteEndDocument();
        }

        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }
}
