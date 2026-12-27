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
        var scripts = new Dictionary<string, string>(StringComparer.Ordinal);
        var callEvidence = new List<CallEvidence>();
        var constantEvidence = new List<ConstantEvidence>();
        var layoutEvidence = new List<LayoutEvidence>();

        foreach (var function in functionReferences)
        {
            ArgumentNullException.ThrowIfNull(function);
            var subscription = GetSubscription(subscriptions, function.SubId);
            subscription.AddSource(function.ScriptUri);
            subscription.MarkDefined();
            subscription.MergeName(function.Name);
            subscription.MergeArguments(function.Arguments);
            subscription.MergeSourceLine(function.SourceLine);
        }

        foreach (var call in callReferences)
        {
            ArgumentNullException.ThrowIfNull(call);
            var caller = GetSubscription(subscriptions, call.CallerSubId);
            caller.AddSource(call.ScriptUri);
            caller.MergeName(call.CallerName);

            var callee = string.Equals(call.CalleeSubId, call.CallerSubId, StringComparison.Ordinal)
                ? caller
                : GetSubscription(subscriptions, call.CalleeSubId);
            callee.MergeName(call.CalleeName);
            callEvidence.Add(new CallEvidence(call, caller, callee));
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
                subscription = GetSubscription(subscriptions, constant.FunctionSubId);
                subscription.AddSource(constant.ScriptUri);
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
                subscription = GetSubscription(subscriptions, layout.FunctionSubId);
                subscription.AddSource(layout.ScriptUri);
                subscription.MarkDefined();
            }
            else
            {
                AddScript(scripts, layout.ScriptUri);
            }

            layoutEvidence.Add(new LayoutEvidence(layout, subscription));
        }

        var nodes = new List<XrefNode>();
        var edges = new List<XrefEdge>();
        foreach (var subscription in subscriptions.Values.OrderBy(item => item.SubId, StringComparer.Ordinal))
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
                : CreateSubscriptionNodeId(evidence.Subscription.SubId);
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
                CreateSubscriptionNodeId(evidence.Caller.SubId),
                CreateSubscriptionNodeId(evidence.Callee.SubId),
                CallsExternalSub,
                CreateCallEdgeMetadata(evidence)));
        }

        foreach (var evidence in layoutEvidence)
        {
            var sourceId = evidence.Subscription is null
                ? CreateScriptNodeId(evidence.Layout.ScriptUri)
                : CreateSubscriptionNodeId(evidence.Subscription.SubId);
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

    private static SubscriptionDescriptor GetSubscription(
        Dictionary<string, SubscriptionDescriptor> subscriptions,
        string subId)
    {
        var normalizedSubId = subId.Trim();
        if (!subscriptions.TryGetValue(normalizedSubId, out var subscription))
        {
            subscription = new SubscriptionDescriptor(normalizedSubId);
            subscriptions.Add(normalizedSubId, subscription);
        }

        return subscription;
    }

    private static void AddScript(Dictionary<string, string> scripts, string scriptUri)
    {
        var normalizedUri = scriptUri.Trim();
        scripts.TryAdd(normalizedUri, normalizedUri);
    }

    private static XrefNode CreateSubscriptionNode(SubscriptionDescriptor subscription)
    {
        var sourceUri = subscription.SourceUris.Count switch
        {
            0 => string.Concat("xref://xq/sub/", Uri.EscapeDataString(subscription.SubId)),
            1 => subscription.SourceUris.Single(),
            _ => throw new InvalidOperationException(
                $"XQ sub ID '{subscription.SubId}' belongs to more than one script."),
        };

        return XrefGraphSupport.CreateNode(
            CreateSubscriptionNodeId(subscription.SubId),
            "XqScript",
            subscription.SubId,
            sourceUri,
            writer =>
            {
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
            scriptUri,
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
            writer.WriteString("callerSubId", evidence.Call.CallerSubId);
            writer.WriteString("calleeSubId", evidence.Call.CalleeSubId);
            XrefGraphSupport.WriteOptionalString(writer, "callerMappedName", evidence.Caller.Name);
            XrefGraphSupport.WriteOptionalString(writer, "calleeMappedName", evidence.Callee.Name);
            if (evidence.Call.SourceLine is not null)
            {
                writer.WriteNumber("sourceLine", evidence.Call.SourceLine.Value);
            }

            if (evidence.Caller.Arguments is not null)
            {
                writer.WriteStartArray("arguments");
                foreach (var argument in evidence.Caller.Arguments)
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

        if (constant.Kind is XqConstantKind.Crc32 or XqConstantKind.String &&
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

    private static string CreateSubscriptionNodeId(string subId) => string.Concat("xq-script:", subId);

    private static string CreateScriptNodeId(string scriptUri) => string.Concat("xq-script:script:", scriptUri);

    private static string CreateConstantNodeId(string key) => string.Concat("constant-id:", key);

    private static string CreateUiLayoutNodeId(string layoutUri) => string.Concat("ui-layout:", layoutUri);

    private sealed class SubscriptionDescriptor
    {
        public SubscriptionDescriptor(string subId)
        {
            SubId = subId;
        }

        public string SubId { get; }

        public HashSet<string> SourceUris { get; } = new(StringComparer.Ordinal);

        public string? Name { get; private set; }

        public IReadOnlyList<string>? Arguments { get; private set; }

        public int? SourceLine { get; private set; }

        public bool IsDefined { get; private set; }

        public void AddSource(string scriptUri) => SourceUris.Add(scriptUri.Trim());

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
