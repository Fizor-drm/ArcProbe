using System.Globalization;
using System.Numerics;
using System.Text.Json;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Xref;
using ArcProbe.Xref.Model;

namespace ArcProbe.Xref.Indexing;

public sealed class XqXrefIndexer
{
    public const string CallsExternalSub = XrefRelations.CallsExternalSub;
    public const string ControlsUiLayout = XrefRelations.ControlsUiLayout;
    public const string ReferencesConstantId = XrefRelations.ReferencesConstantId;

    public XrefSnapshot Index(
        IEnumerable<XqFunctionReference>? functions = null,
        IEnumerable<XqCallReference>? calls = null,
        IEnumerable<XqConstantReference>? constants = null,
        IEnumerable<XqLayoutReference>? layouts = null,
        IReadOnlyDictionary<string, string>? inputSha256 = null)
    {
        var functionReferences = Materialize(functions);
        var callReferences = Materialize(calls);
        var constantReferences = Materialize(constants);
        var layoutReferences = Materialize(layouts);
        var subscriptions = new Dictionary<string, SubscriptionDescriptor>(StringComparer.Ordinal);
        var subscriptionsBySubId = new Dictionary<string, List<SubscriptionDescriptor>>(StringComparer.Ordinal);
        var scripts = new Dictionary<string, string>(StringComparer.Ordinal);
        var callEvidence = new List<CallEvidence>();
        var constantEvidence = new List<ConstantEvidence>();
        var layoutEvidence = new List<LayoutEvidence>();

        foreach (var function in functionReferences)
        {
            ArgumentNullException.ThrowIfNull(function);
            var subscription = GetSubscription(
                subscriptions,
                subscriptionsBySubId,
                function.ScriptUri,
                function.SubId);
            subscription.MarkDefined();
            subscription.MergeName(function.Name);
            subscription.MergeArguments(function.Arguments);
            subscription.MergeSourceLine(function.SourceLine);
        }

        foreach (var constant in constantReferences)
        {
            ArgumentNullException.ThrowIfNull(constant);
            if (!TryNormalizeConstant(constant, out var constantId))
            {
                continue;
            }

            SubscriptionDescriptor? subscription = null;
            if (constant.FunctionSubId is not null)
            {
                subscription = GetSubscription(
                    subscriptions,
                    subscriptionsBySubId,
                    constant.ScriptUri,
                    constant.FunctionSubId);
                subscription.MarkDefined();
            }
            else
            {
                AddScript(scripts, constant.ScriptUri);
            }

            constantEvidence.Add(new ConstantEvidence(constant, constantId, subscription));
        }

        foreach (var layout in layoutReferences)
        {
            ArgumentNullException.ThrowIfNull(layout);
            SubscriptionDescriptor? subscription = null;
            if (layout.FunctionSubId is not null)
            {
                subscription = GetSubscription(
                    subscriptions,
                    subscriptionsBySubId,
                    layout.ScriptUri,
                    layout.FunctionSubId);
                subscription.MarkDefined();
            }
            else
            {
                AddScript(scripts, layout.ScriptUri);
            }

            layoutEvidence.Add(new LayoutEvidence(layout, subscription));
        }

        foreach (var call in callReferences)
        {
            ArgumentNullException.ThrowIfNull(call);
            var caller = GetSubscription(
                subscriptions,
                subscriptionsBySubId,
                call.ScriptUri,
                call.CallerSubId);
            caller.MergeName(call.CallerName);

            var callee = ResolveCallee(
                subscriptions,
                subscriptionsBySubId,
                call,
                caller);
            callee.MergeName(call.CalleeName);
            callEvidence.Add(new CallEvidence(call, caller, callee));
        }

        var nodes = new List<XrefNode>();
        var edges = new List<XrefEdge>();
        foreach (var subscription in subscriptions.Values
                     .OrderBy(item => item.ScriptUri, StringComparer.Ordinal)
                     .ThenBy(item => item.SubId, StringComparer.Ordinal))
        {
            nodes.Add(CreateSubscriptionNode(subscription));
        }

        foreach (var scriptUri in scripts.Keys.OrderBy(item => item, StringComparer.Ordinal))
        {
            nodes.Add(CreateScriptNode(scriptUri));
        }

        foreach (var evidence in constantEvidence)
        {
            var constant = evidence.Constant;
            var sourceId = evidence.Subscription is null
                ? CreateScriptNodeId(constant.ScriptUri)
                : CreateSubscriptionNodeId(evidence.Subscription.DomainKey);
            var targetId = CreateConstantNodeId(evidence.ConstantId.Key);
            nodes.Add(CreateConstantNode(targetId, evidence.ConstantId));
            edges.Add(new XrefEdge(
                sourceId,
                targetId,
                ReferencesConstantId,
                CreateConstantEdgeMetadata(evidence)));
        }

        foreach (var evidence in callEvidence)
        {
            edges.Add(new XrefEdge(
                CreateSubscriptionNodeId(evidence.Caller.DomainKey),
                CreateSubscriptionNodeId(evidence.Callee.DomainKey),
                CallsExternalSub,
                CreateCallEdgeMetadata(evidence)));
        }

        foreach (var evidence in layoutEvidence)
        {
            var sourceId = evidence.Subscription is null
                ? CreateScriptNodeId(evidence.Layout.ScriptUri)
                : CreateSubscriptionNodeId(evidence.Subscription.DomainKey);
            nodes.Add(XrefGraphSupport.CreateUiLayoutNode(evidence.Layout.LayoutUri));
            edges.Add(new XrefEdge(
                sourceId,
                CreateUiLayoutNodeId(evidence.Layout.LayoutUri),
                ControlsUiLayout,
                CreateLayoutEdgeMetadata(evidence)));
        }

        return XrefGraphSupport.Finish(nodes, edges, inputSha256);
    }

    private static IReadOnlyList<T> Materialize<T>(IEnumerable<T>? values)
        where T : class
    {
        return values?.ToArray() ?? [];
    }

    public static string CreateSubscriptionDomainKey(string scriptUri, string subId)
    {
        if (string.IsNullOrWhiteSpace(scriptUri))
        {
            throw new ArgumentException("A script URI is required.", nameof(scriptUri));
        }

        if (string.IsNullOrWhiteSpace(subId))
        {
            throw new ArgumentException("A sub ID is required.", nameof(subId));
        }

        var normalizedScriptUri = scriptUri.Trim();
        var normalizedSubId = subId.Trim();
        return string.Concat(
            "sub:",
            normalizedScriptUri.Length.ToString(CultureInfo.InvariantCulture),
            ":",
            normalizedScriptUri,
            ":",
            normalizedSubId.Length.ToString(CultureInfo.InvariantCulture),
            ":",
            normalizedSubId);
    }

    public static string CreateUnresolvedSubscriptionDomainKey(string subId)
    {
        if (string.IsNullOrWhiteSpace(subId))
        {
            throw new ArgumentException("A sub ID is required.", nameof(subId));
        }

        var normalizedSubId = subId.Trim();
        return string.Concat(
            "unresolved:",
            normalizedSubId.Length.ToString(CultureInfo.InvariantCulture),
            ":",
            normalizedSubId);
    }

    private static SubscriptionDescriptor GetSubscription(
        Dictionary<string, SubscriptionDescriptor> subscriptions,
        Dictionary<string, List<SubscriptionDescriptor>> subscriptionsBySubId,
        string scriptUri,
        string subId)
    {
        var normalizedScriptUri = scriptUri.Trim();
        var normalizedSubId = subId.Trim();
        var domainKey = CreateSubscriptionDomainKey(normalizedScriptUri, normalizedSubId);
        if (!subscriptions.TryGetValue(domainKey, out var subscription))
        {
            subscription = new SubscriptionDescriptor(normalizedScriptUri, normalizedSubId, domainKey);
            subscriptions.Add(domainKey, subscription);
            if (!subscriptionsBySubId.TryGetValue(normalizedSubId, out var sameSubId))
            {
                sameSubId = [];
                subscriptionsBySubId.Add(normalizedSubId, sameSubId);
            }

            sameSubId.Add(subscription);
        }

        return subscription;
    }

    private static SubscriptionDescriptor GetUnresolvedSubscription(
        Dictionary<string, SubscriptionDescriptor> subscriptions,
        string subId)
    {
        var normalizedSubId = subId.Trim();
        var domainKey = CreateUnresolvedSubscriptionDomainKey(normalizedSubId);
        if (!subscriptions.TryGetValue(domainKey, out var subscription))
        {
            subscription = new SubscriptionDescriptor(scriptUri: null, normalizedSubId, domainKey);
            subscriptions.Add(domainKey, subscription);
        }

        return subscription;
    }

    private static SubscriptionDescriptor ResolveCallee(
        Dictionary<string, SubscriptionDescriptor> subscriptions,
        Dictionary<string, List<SubscriptionDescriptor>> subscriptionsBySubId,
        XqCallReference call,
        SubscriptionDescriptor caller)
    {
        if (call.CalleeScriptUri is not null)
        {
            return string.Equals(call.CalleeScriptUri, call.ScriptUri, StringComparison.Ordinal) &&
                   string.Equals(call.CalleeSubId, call.CallerSubId, StringComparison.Ordinal)
                ? caller
                : GetSubscription(
                    subscriptions,
                    subscriptionsBySubId,
                    call.CalleeScriptUri,
                    call.CalleeSubId);
        }

        if (string.Equals(call.CalleeSubId, call.CallerSubId, StringComparison.Ordinal))
        {
            return caller;
        }

        if (subscriptionsBySubId.TryGetValue(call.CalleeSubId, out var candidates))
        {
            var local = candidates.FirstOrDefault(candidate =>
                string.Equals(candidate.ScriptUri, call.ScriptUri, StringComparison.Ordinal));
            if (local is not null)
            {
                return local;
            }

            if (candidates.Count == 1)
            {
                return candidates[0];
            }
        }

        return GetUnresolvedSubscription(subscriptions, call.CalleeSubId);
    }

    private static void AddScript(Dictionary<string, string> scripts, string scriptUri)
    {
        var normalizedUri = scriptUri.Trim();
        scripts.TryAdd(normalizedUri, normalizedUri);
    }

    private static XrefNode CreateSubscriptionNode(SubscriptionDescriptor subscription)
    {
        var sourceUri = subscription.ScriptUri ??
            string.Concat("xref://xq/sub/", Uri.EscapeDataString(subscription.SubId));

        return XrefGraphSupport.CreateNode(
            CreateSubscriptionNodeId(subscription.DomainKey),
            "XqScript",
            subscription.DomainKey,
            sourceUri,
            writer =>
            {
                XrefGraphSupport.WriteOptionalString(writer, "scriptUri", subscription.ScriptUri);
                writer.WriteString("subId", subscription.SubId);
                writer.WriteBoolean("defined", subscription.IsDefined);
                XrefGraphSupport.WriteOptionalString(writer, "mappedName", subscription.Name);
                if (subscription.SourceLine is not null)
                {
                    writer.WriteNumber("sourceLine", subscription.SourceLine.Value);
                }

                if (subscription.Arguments is not null)
                {
                    writer.WriteStartArray("arguments");
                    foreach (var argument in subscription.Arguments)
                    {
                        writer.WriteStringValue(argument);
                    }

                    writer.WriteEndArray();
                }
            });
    }

    private static XrefNode CreateScriptNode(string scriptUri)
    {
        return XrefGraphSupport.CreateNode(
            CreateScriptNodeId(scriptUri),
            "XqScript",
            string.Concat("script:", scriptUri),
            scriptUri,
            writer => writer.WriteString("scriptUri", scriptUri));
    }

    private static XrefNode CreateConstantNode(string id, ConstantId constantId)
    {
        return XrefGraphSupport.CreateNode(
            id,
            "ConstantId",
            constantId.Key,
            string.Concat("xref://xq/constant/", Uri.EscapeDataString(constantId.Key)),
            writer =>
            {
                writer.WriteString("key", constantId.Key);
                writer.WriteString("kind", constantId.Kind);
            });
    }

    private static string CreateCallEdgeMetadata(CallEvidence evidence)
    {
        return XrefGraphSupport.CreateMetadataJson(writer =>
        {
            writer.WriteString("callerScriptUri", evidence.Caller.ScriptUri ?? evidence.Call.ScriptUri);
            XrefGraphSupport.WriteOptionalString(writer, "calleeScriptUri", evidence.Callee.ScriptUri);
            writer.WriteString("callerSubId", evidence.Caller.SubId);
            writer.WriteString("calleeSubId", evidence.Callee.SubId);
            XrefGraphSupport.WriteOptionalString(writer, "callerMappedName", evidence.Caller.Name);
            XrefGraphSupport.WriteOptionalString(writer, "calleeMappedName", evidence.Callee.Name);
            if (evidence.Call.SourceLine is not null)
            {
                writer.WriteNumber("sourceLine", evidence.Call.SourceLine.Value);
            }

            if (evidence.Call.Arguments is not null)
            {
                writer.WriteStartArray("arguments");
                foreach (var argument in evidence.Call.Arguments)
                {
                    writer.WriteStringValue(argument);
                }

                writer.WriteEndArray();
            }
        });
    }

    private static string CreateConstantEdgeMetadata(ConstantEvidence evidence)
    {
        return XrefGraphSupport.CreateMetadataJson(writer =>
        {
            writer.WriteString("constantId", evidence.ConstantId.Key);
            writer.WriteString("kind", evidence.ConstantId.Kind);
            writer.WriteString("rawValue", evidence.Constant.RawValue);
            XrefGraphSupport.WriteOptionalString(writer, "name", evidence.Constant.Name);
            XrefGraphSupport.WriteOptionalString(
                writer,
                "functionScriptUri",
                evidence.Subscription?.ScriptUri);
            XrefGraphSupport.WriteOptionalString(writer, "functionSubId", evidence.Constant.FunctionSubId);
            if (evidence.Constant.SourceLine is not null)
            {
                writer.WriteNumber("sourceLine", evidence.Constant.SourceLine.Value);
            }
        });
    }

    private static string CreateLayoutEdgeMetadata(LayoutEvidence evidence)
    {
        return XrefGraphSupport.CreateMetadataJson(writer =>
        {
            writer.WriteString("layoutUri", evidence.Layout.LayoutUri);
            XrefGraphSupport.WriteOptionalString(
                writer,
                "functionScriptUri",
                evidence.Subscription?.ScriptUri);
            XrefGraphSupport.WriteOptionalString(writer, "functionSubId", evidence.Layout.FunctionSubId);
            if (evidence.Layout.SourceLine is not null)
            {
                writer.WriteNumber("sourceLine", evidence.Layout.SourceLine.Value);
            }
        });
    }

    private static bool TryNormalizeConstant(XqConstantReference constant, out ConstantId constantId)
    {
        if (constant.Kind == XqConstantKind.Number &&
            BigInteger.TryParse(
                constant.Value.Trim(),
                NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture,
                out var integer))
        {
            constantId = new ConstantId("integer", string.Concat("int:", integer.ToString(CultureInfo.InvariantCulture)));
            return true;
        }

        if (constant.Kind == XqConstantKind.Crc32 &&
            TryReadCrc32(constant.Value, out var crc32))
        {
            constantId = new ConstantId("crc32", $"crc32:0x{crc32:X8}");
            return true;
        }

        constantId = default!;
        return false;
    }

    private static bool TryReadCrc32(string value, out uint crc32)
    {
        var trimmed = value.Trim();
        var digits = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? trimmed[2..] : trimmed;
        if (digits.Length is < 1 or > 8)
        {
            crc32 = 0;
            return false;
        }

        return uint.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out crc32);
    }

    private static string CreateSubscriptionNodeId(string domainKey) => string.Concat("xq-script:", domainKey);

    private static string CreateScriptNodeId(string scriptUri) => string.Concat("xq-script:script:", scriptUri);

    private static string CreateConstantNodeId(string key) => string.Concat("constant-id:", key);

    private static string CreateUiLayoutNodeId(string layoutUri) => string.Concat("ui-layout:", layoutUri);

    private sealed class SubscriptionDescriptor
    {
        public SubscriptionDescriptor(string? scriptUri, string subId, string domainKey)
        {
            ScriptUri = scriptUri;
            SubId = subId;
            DomainKey = domainKey;
        }

        public string? ScriptUri { get; }

        public string SubId { get; }

        public string DomainKey { get; }

        public string? Name { get; private set; }

        public IReadOnlyList<string>? Arguments { get; private set; }

        public int? SourceLine { get; private set; }

        public bool IsDefined { get; private set; }

        public void MarkDefined() => IsDefined = true;

        public void MergeName(string? name)
        {
            var normalized = name is null || string.Equals(name.Trim(), SubId, StringComparison.Ordinal)
                ? null
                : name.Trim();
            if (normalized is null)
            {
                return;
            }

            if (Name is not null && !string.Equals(Name, normalized, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"XQ sub ID '{SubId}' has conflicting mapped names '{Name}' and '{normalized}'.");
            }

            Name = normalized;
        }

        public void MergeArguments(IReadOnlyList<string> arguments)
        {
            if (Arguments is null)
            {
                Arguments = arguments;
                return;
            }

            if (!Arguments.SequenceEqual(arguments, StringComparer.Ordinal))
            {
                throw new InvalidOperationException(
                    $"XQ sub ID '{SubId}' has conflicting function arguments.");
            }
        }

        public void MergeSourceLine(int? sourceLine)
        {
            if (sourceLine is null)
            {
                return;
            }

            if (SourceLine is not null && SourceLine != sourceLine)
            {
                throw new InvalidOperationException(
                    $"XQ sub ID '{SubId}' has conflicting source lines.");
            }

            SourceLine = sourceLine;
        }
    }

    private sealed record CallEvidence(
        XqCallReference Call,
        SubscriptionDescriptor Caller,
        SubscriptionDescriptor Callee);

    private sealed record ConstantEvidence(
        XqConstantReference Constant,
        ConstantId ConstantId,
        SubscriptionDescriptor? Subscription);

    private sealed record LayoutEvidence(
        XqLayoutReference Layout,
        SubscriptionDescriptor? Subscription);

    private sealed record ConstantId(string Kind, string Key);
}
