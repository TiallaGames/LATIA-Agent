using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LLATIA.Agent.Routing;

public sealed class AdaptiveRoutingReceiptStore
{
    private const int SchemaVersion = 1;
    private const int MaximumDecisions = 128;
    private const int MaximumFeedback = 256;
    private const int MaximumStoredRanks = 16;
    private const long MaximumFileBytes = 2 * 1024 * 1024;
    private readonly object _gate = new();
    private readonly string? _path;
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };
    private readonly List<AdaptiveRouteDecision> _decisions = [];
    private readonly List<AdaptiveRouteFeedback> _feedback = [];
    private bool _canPersist = true;

    public AdaptiveRoutingReceiptStore(string? directory = null)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            Health = "memory-only";
            return;
        }

        var root = Path.GetFullPath(directory);
        Directory.CreateDirectory(root);
        _path = Path.Combine(root, "route-receipts.v1.json");
        Load();
    }

    public string Health { get; private set; } = "ready";

    public IReadOnlyList<AdaptiveRouteDecision> RecentDecisions
    {
        get
        {
            lock (_gate)
            {
                return _decisions.AsEnumerable().Reverse().ToArray();
            }
        }
    }

    public IReadOnlyList<AdaptiveRouteFeedback> Feedback
    {
        get
        {
            lock (_gate)
            {
                return _feedback.ToArray();
            }
        }
    }

    public void RecordDecision(AdaptiveRouteDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        decision = Sanitize(decision);
        lock (_gate)
        {
            _decisions.RemoveAll(item => string.Equals(
                item.DecisionId,
                decision.DecisionId,
                StringComparison.Ordinal));
            _decisions.Add(decision);
            TrimHead(_decisions, MaximumDecisions);
            SaveUnsafe();
        }
    }

    public void RecordFeedback(AdaptiveRouteFeedback feedback)
    {
        ArgumentNullException.ThrowIfNull(feedback);
        feedback = feedback with
        {
            FeedbackId = Bound(feedback.FeedbackId, 160),
            DecisionId = Bound(feedback.DecisionId, 160),
            SelectedCandidateId = Bound(feedback.SelectedCandidateId, 512),
            ReplacementCandidateId = Bound(feedback.ReplacementCandidateId, 512),
        };
        lock (_gate)
        {
            _feedback.Add(feedback);
            TrimHead(_feedback, MaximumFeedback);
            SaveUnsafe();
        }
    }

    public static string Fingerprint(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(digest.AsSpan(0, 12)).ToLowerInvariant();
    }

    private void Load()
    {
        if (_path is null || !File.Exists(_path)) return;
        try
        {
            var info = new FileInfo(_path);
            if (info.Length > MaximumFileBytes)
            {
                throw new InvalidDataException("Route receipt journal exceeds its bounded size.");
            }
            using var stream = new FileStream(
                _path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 16 * 1024,
                FileOptions.SequentialScan);
            var snapshot = JsonSerializer.Deserialize<Snapshot>(stream, _json)
                           ?? throw new InvalidDataException("Route receipt journal is empty.");
            if (snapshot.Version != SchemaVersion)
            {
                throw new InvalidDataException($"Unsupported route receipt version {snapshot.Version}.");
            }
            _decisions.AddRange((snapshot.Decisions ?? [])
                .TakeLast(MaximumDecisions)
                .Select(Sanitize));
            _feedback.AddRange((snapshot.Feedback ?? []).TakeLast(MaximumFeedback));
        }
        catch (Exception exception) when (exception is IOException
                                          or UnauthorizedAccessException
                                          or JsonException
                                          or InvalidDataException)
        {
            _canPersist = false;
            Health = $"read-only ({exception.GetType().Name})";
        }
    }

    private void SaveUnsafe()
    {
        if (_path is null || !_canPersist) return;
        var temporary = _path + ".tmp";
        try
        {
            using (var stream = new FileStream(
                       temporary,
                       FileMode.Create,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 16 * 1024,
                       FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream, new Snapshot
                {
                    Version = SchemaVersion,
                    Decisions = _decisions.ToArray(),
                    Feedback = _feedback.ToArray(),
                }, _json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
            Health = "ready";
        }
        catch (Exception exception) when (exception is IOException
                                          or UnauthorizedAccessException
                                          or ArgumentException
                                          or NotSupportedException
                                          or InvalidOperationException)
        {
            Health = $"write-failed ({exception.GetType().Name})";
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
        }
    }

    private static void TrimHead<T>(List<T> values, int maximum)
    {
        if (values.Count > maximum)
        {
            values.RemoveRange(0, values.Count - maximum);
        }
    }

    private static AdaptiveRouteDecision Sanitize(AdaptiveRouteDecision decision)
        => decision with
        {
            DecisionId = Bound(decision.DecisionId, 160),
            SelectedCandidateId = Bound(decision.SelectedCandidateId, 512),
            ProviderId = Bound(decision.ProviderId, 256),
            Model = Bound(decision.Model, 256),
            DataBoundary = Bound(decision.DataBoundary, 128),
            Reason = Bound(decision.Reason, 1_024),
            OverrideCandidateId = Bound(decision.OverrideCandidateId, 512),
            SessionFingerprint = Bound(decision.SessionFingerprint, 32),
            TurnFingerprint = Bound(decision.TurnFingerprint, 32),
            RankedCandidates = (decision.RankedCandidates ?? [])
                .Take(MaximumStoredRanks)
                .Select(rank => rank with
                {
                    CandidateId = Bound(rank.CandidateId, 512),
                    ProviderId = Bound(rank.ProviderId, 256),
                    Model = Bound(rank.Model, 256),
                    Reason = Bound(rank.Reason, 512),
                    Score = double.IsFinite(rank.Score) ? rank.Score : 0d,
                })
                .ToArray(),
        };

    private static string Bound(string? value, int maximum)
    {
        var text = value?.Trim() ?? string.Empty;
        return text.Length <= maximum ? text : text[..maximum];
    }

    private sealed class Snapshot
    {
        public int Version { get; set; }
        public IReadOnlyList<AdaptiveRouteDecision>? Decisions { get; set; }
        public IReadOnlyList<AdaptiveRouteFeedback>? Feedback { get; set; }
    }
}
