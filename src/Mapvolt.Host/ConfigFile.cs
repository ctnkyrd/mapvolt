using System.Collections.Immutable;
using System.Text;
using Mapvolt.Config;

namespace Mapvolt.Host;

/// <summary>Reads and checks the document of the command line.</summary>
internal static class ConfigFile
{
    /// <summary>Largest document that is read. A document of 100 layers has about 30 KB.</summary>
    public const int LargestChars = 4 * 1024 * 1024;

    /// <exception cref="StartupRefusedException">The file cannot be read, or the document has errors. All of them are listed.</exception>
    public static ConfigurationDocument Load(string file)
    {
        var text = Read(file);
        var result = ConfigurationDocument.Parse(text);
        if (result.Document is { } document)
        {
            return document;
        }
        throw new StartupRefusedException([.. result.Errors.Select(e => Line(file, e))]);
    }

    /// <summary>The form that editors and compilers know: <c>file:line:column: text</c>.</summary>
    public static string Line(string file, ConfigurationError error) => $"{Place(file, error)}{error.Message}";

    /// <summary>The start of <see cref="Line"/>: the file of the command line and two numbers.</summary>
    public static OperatorText Place(string file, ConfigurationError error) =>
        new($"{file}:{error.Line}:{error.Column}: ");

    private static string Read(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(
                stream,
                new UTF8Encoding(false, true),
                detectEncodingFromByteOrderMarks: true
            );
            var text = new StringBuilder();
            var buffer = new char[8192];
            int read;
            while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                text.Append(buffer, 0, read);
                if (text.Length > LargestChars)
                {
                    throw Refused(
                        file,
                        $"The file is larger than {LargestChars / (1024 * 1024)} MB. Is this a configuration document?"
                    );
                }
            }
            return text.ToString();
        }
        catch (Exception error)
            when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // The message of the system names the path again and, for a bad encoding, the position. Our words are enough.
            var reason = error switch
            {
                FileNotFoundException or DirectoryNotFoundException =>
                    "The file does not exist. Check the path of --config.",
                UnauthorizedAccessException => "The file is not readable for this user. Check its permissions.",
                DecoderFallbackException => "The file is not UTF-8 text. Save it as UTF-8.",
                _ => "The file cannot be read. Check that --config names a file and not a folder.",
            };
            throw Refused(file, reason);
        }
    }

    private static StartupRefusedException Refused(string file, string reason) => new([$"{file}: {reason}"]);
}
