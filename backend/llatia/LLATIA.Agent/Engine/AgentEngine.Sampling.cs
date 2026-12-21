
using System.Text;
using System.Text.Json.Nodes;
using LLATIA.Agent.Providers;

namespace LLATIA.Agent.Engine;

public sealed record AgentSamplingResult(
    string Text,
    string Model,
    string FinishReason,
    IReadOnlyList<ModelToolCall> ToolCalls);

public sealed partial class AgentEngine
{
    public async ValueTask<AgentSamplingResult> SampleModelAsync(
        IReadOnlyList<ModelMessage> messages,
        IReadOnlyList<JsonObject> tools,
        string? model,
        int maxOutputTokens,
        double? temperature,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(tools);
        if (messages.Count == 0)
        {
            throw new ArgumentException("Sampling requires at least one message.", nameof(messages));
        }

        if (maxOutputTokens <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOutputTokens));
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_state == AgentEngineState.Disposed, this);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _lifetime.Token);
        var selectedModel = string.IsNullOrWhiteSpace(model) ? _options.Model : model.Trim();
        var request = new ModelChatRequest
        {
            Model = selectedModel,
            Messages = messages,
            Tools = tools,
            MaxOutputTokens = maxOutputTokens,
            Temperature = temperature,
        };
        var text = new StringBuilder();
        var calls = new SortedDictionary<int, SamplingToolAccumulator>();
        var finishReason = "stop";
        var responseModel = selectedModel;
        var sawFinish = false;
        await foreach (var item in _providerRuntime.Current
                           .StreamChatAsync(request, linked.Token)
                           .WithCancellation(linked.Token)
                           .ConfigureAwait(false))
        {
            switch (item)
            {
                case ProviderFailureEvent failure:
                    throw failure.ToException();
                case TextDeltaEvent delta:
                    text.Append(delta.Text);
                    break;
                case ToolCallDeltaEvent delta:
                    if (!calls.TryGetValue(delta.Index, out var accumulator))
                    {
                        accumulator = new SamplingToolAccumulator(delta.Index);
                        calls.Add(delta.Index, accumulator);
                    }

                    accumulator.Apply(delta);
                    break;
                case FinishEvent finish:
                    finishReason = finish.Reason;
                    responseModel = string.IsNullOrWhiteSpace(finish.Model)
                        ? selectedModel
                        : finish.Model;
                    sawFinish = true;
                    break;
            }
        }

        if (!sawFinish)
        {
            throw new ModelProviderException(
                ModelProviderErrorKind.StreamInterrupted,
                "The sampling provider stream ended before a finish event.");
        }

        await _providerRuntime.MarkSuccessAsync(linked.Token).ConfigureAwait(false);
        return new AgentSamplingResult(
            VisibleSamplingText(text.ToString()),
            responseModel,
            finishReason,
            calls.Values.Select(item => item.Build()).ToArray());
    }

    private static string VisibleSamplingText(string value)
    {
        var visible = new StringBuilder(value.Length);
        var depth = 0;
        for (var index = 0; index < value.Length;)
        {
            if (TryReadThinkTag(value, index, closing: false, out var next))
            {
                depth++;
                index = next;
                continue;
            }

            if (depth > 0 && TryReadThinkTag(value, index, closing: true, out next))
            {
                depth--;
                index = next;
                continue;
            }

            if (depth == 0)
            {
                visible.Append(value[index]);
            }

            index++;
        }

        return visible.ToString();
    }

    private static bool TryReadThinkTag(
        string value,
        int index,
        bool closing,
        out int next)
    {
        var marker = closing ? "</think" : "<think";
        next = index;
        if (!value.AsSpan(index).StartsWith(marker, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var boundary = index + marker.Length;
        if (boundary < value.Length
            && value[boundary] != '>'
            && value[boundary] != '/'
            && !char.IsWhiteSpace(value[boundary]))
        {
            return false;
        }

        var end = value.IndexOf('>', boundary);
        next = end < 0 ? value.Length : end + 1;
        return true;
    }

    private sealed class SamplingToolAccumulator(int index)
    {
        private readonly StringBuilder _arguments = new();
        private string? _id;
        private string? _name;
        private JsonNode? _initialArguments;

        public void Apply(ToolCallDeltaEvent delta)
        {
            _id ??= delta.Id;
            _name ??= delta.Name;
            _initialArguments ??= delta.InitialArguments?.DeepClone();
            if (!string.IsNullOrEmpty(delta.ArgumentsDelta))
            {
                _arguments.Append(delta.ArgumentsDelta);
            }
        }

        public ModelToolCall Build()
        {
            if (string.IsNullOrWhiteSpace(_name))
            {
                throw new ModelProviderException(
                    ModelProviderErrorKind.ProtocolError,
                    $"Sampling tool call {index} omitted its name.");
            }

            JsonNode? arguments = _initialArguments?.DeepClone();
            if (_arguments.Length > 0)
            {
                try
                {
                    arguments = JsonNode.Parse(_arguments.ToString());
                }
                catch (System.Text.Json.JsonException exception)
                {
                    throw new ModelProviderException(
                        ModelProviderErrorKind.ProtocolError,
                        $"Sampling tool call {index} returned invalid arguments.",
                        innerException: exception);
                }
            }

            return new ModelToolCall(
                string.IsNullOrWhiteSpace(_id) ? $"sampling_call_{index}" : _id,
                _name,
                arguments ?? new JsonObject());
        }
    }
}
