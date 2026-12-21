namespace LLATIA.PluginHost;

internal static class Program
{
    private static readonly System.Text.UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task<int> Main()
    {
        Console.InputEncoding = Utf8NoBom;
        Console.OutputEncoding = Utf8NoBom;
        try
        {
            await using var server = new PluginHostServer(Console.In, Console.Out);
            return await server.RunAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await Console.Error.WriteLineAsync(
                $"PluginHost terminated: {HostErrorRedactor.TypeOnly(exception)}")
                .ConfigureAwait(false);
            return 70;
        }
    }
}
