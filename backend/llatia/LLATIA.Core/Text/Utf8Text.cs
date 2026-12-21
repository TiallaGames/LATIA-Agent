using System.Diagnostics;
using System.Text;

namespace LLATIA.Core.Text;

public static class Utf8Text
{
    public static UTF8Encoding NoBom { get; } = new(encoderShouldEmitUTF8Identifier: false);

    public static void ConfigureConsole()
    {
        try
        {
            Console.InputEncoding = NoBom;
            Console.OutputEncoding = NoBom;
        }
        catch (IOException)
        {
        }
    }

    public static void ConfigureRedirectedStandardStreams(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);

        if (startInfo.RedirectStandardInput)
        {
            startInfo.StandardInputEncoding = NoBom;
        }

        if (startInfo.RedirectStandardOutput)
        {
            startInfo.StandardOutputEncoding = NoBom;
        }

        if (startInfo.RedirectStandardError)
        {
            startInfo.StandardErrorEncoding = NoBom;
        }
    }
}
