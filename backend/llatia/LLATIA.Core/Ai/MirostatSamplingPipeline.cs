
using LLama.Native;
using LLama.Sampling;

namespace LLATIA.Core.Ai;

public sealed class MirostatSamplingPipeline : BaseSamplingPipeline
{
    public int Version { get; init; } = 2;

    public float Tau { get; init; } = 5.0f;

    public float Eta { get; init; } = 0.1f;

    public uint Seed { get; init; }

    public float Temperature { get; init; } = 0.7f;

    public float RepeatPenalty { get; init; } = 1.1f;

    public int PenaltyCount { get; init; } = 64;

    public int Mv1EstimationWindow { get; init; } = 100;

    protected override SafeLLamaSamplerChainHandle CreateChain(SafeLLamaContextHandle context)
    {
        var chain = SafeLLamaSamplerChainHandle.Create(LLamaSamplerChainParams.Default());

        chain.AddPenalties(context.Vocab.Count, PenaltyCount, RepeatPenalty, 0f, 0f);
        chain.AddTemperature(Temperature);

        if (Version == 1)
            chain.AddMirostat1Sampler(context.Vocab.Count, Seed, Tau, Eta, Mv1EstimationWindow);
        else
            chain.AddMirostat2Sampler(Seed, Tau, Eta);

        return chain;
    }
}
