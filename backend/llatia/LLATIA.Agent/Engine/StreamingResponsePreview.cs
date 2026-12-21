namespace LLATIA.Agent.Engine;

internal sealed class StreamingResponsePreview
{
    private const int MinimumPublishIntervalMilliseconds = 75;
    private const int ImmediateGrowthCharacters = 1_024;

    private string _publishedText = string.Empty;
    private long _lastPublishTick;
    private bool _hasPublished;

    public bool TryBuild(string text, out ResponsePreviewUpdate update)
        => TryBuildCore(text, bypassCadence: false, out update);

    public bool TryBuildImmediate(string text, out ResponsePreviewUpdate update)
        => TryBuildCore(text, bypassCadence: true, out update);

    private bool TryBuildCore(
        string text,
        bool bypassCadence,
        out ResponsePreviewUpdate update)
    {
        update = default;
        text ??= string.Empty;
        if (string.Equals(text, _publishedText, StringComparison.Ordinal))
        {
            return false;
        }

        var replacesPrevious = !text.StartsWith(_publishedText, StringComparison.Ordinal);
        var growth = replacesPrevious ? text.Length : text.Length - _publishedText.Length;
        var now = Environment.TickCount64;
        if (!bypassCadence
            && _hasPublished
            && !replacesPrevious
            && growth < ImmediateGrowthCharacters
            && now - _lastPublishTick < MinimumPublishIntervalMilliseconds)
        {
            return false;
        }

        update = new ResponsePreviewUpdate(
            text,
            replacesPrevious ? text : text[_publishedText.Length..],
            replacesPrevious);
        _publishedText = text;
        _lastPublishTick = now;
        _hasPublished = true;
        return true;
    }
}

internal readonly record struct ResponsePreviewUpdate(
    string Text,
    string Delta,
    bool ReplacesPrevious);
