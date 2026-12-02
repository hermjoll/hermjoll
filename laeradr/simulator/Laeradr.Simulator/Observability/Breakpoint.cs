using Laeradr.Isa.Model;

namespace Laeradr.Simulator.Observability;

public enum BreakpointKind
{
    Rule = 0,
    TemplateExpansion = 1,
    ActorMessage = 2,
}

public readonly record struct RuleBreakpoint(NodeKind KindA, NodeKind KindB)
{
    public bool Matches(NodeKind a, NodeKind b) =>
        (KindA == a && KindB == b) || (KindA == b && KindB == a);
}

public readonly record struct TemplateBreakpoint(uint? TemplateIndex, string? TemplateName)
{
    public bool Matches(uint templateIndex, string templateName)
    {
        if (TemplateIndex is uint idx && idx != templateIndex)
        {
            return false;
        }

        if (TemplateName is not null && !string.Equals(TemplateName, templateName, StringComparison.Ordinal))
        {
            return false;
        }

        return TemplateIndex is not null || TemplateName is not null;
    }
}

public readonly record struct ActorMessageBreakpoint(uint ActorId);

public readonly record struct BreakpointHit(
    BreakpointKind Kind,
    ushort TileId,
    ulong LocalStep,
    NodeKind? KindA = null,
    NodeKind? KindB = null,
    uint? TemplateIndex = null,
    string? TemplateName = null,
    uint? ActorId = null);

public sealed class BreakpointSet
{
    private readonly List<RuleBreakpoint> _ruleBreakpoints = [];
    private readonly List<TemplateBreakpoint> _templateBreakpoints = [];
    private readonly List<ActorMessageBreakpoint> _actorBreakpoints = [];

    public bool HasAny =>
        _ruleBreakpoints.Count > 0 || _templateBreakpoints.Count > 0 || _actorBreakpoints.Count > 0;

    public void AddRule(NodeKind kindA, NodeKind kindB) =>
        _ruleBreakpoints.Add(new RuleBreakpoint(kindA, kindB));

    public void AddTemplate(uint templateIndex) =>
        _templateBreakpoints.Add(new TemplateBreakpoint(templateIndex, null));

    public void AddTemplate(string templateName)
    {
        ArgumentNullException.ThrowIfNull(templateName);
        _templateBreakpoints.Add(new TemplateBreakpoint(null, templateName));
    }

    public void AddActorMessage(uint actorId) =>
        _actorBreakpoints.Add(new ActorMessageBreakpoint(actorId));

    public void Clear()
    {
        _ruleBreakpoints.Clear();
        _templateBreakpoints.Clear();
        _actorBreakpoints.Clear();
    }

    public bool MatchesRule(NodeKind kindA, NodeKind kindB)
    {
        for (var i = 0; i < _ruleBreakpoints.Count; i++)
        {
            if (_ruleBreakpoints[i].Matches(kindA, kindB))
            {
                return true;
            }
        }

        return false;
    }

    public bool MatchesTemplate(uint templateIndex, string templateName)
    {
        for (var i = 0; i < _templateBreakpoints.Count; i++)
        {
            if (_templateBreakpoints[i].Matches(templateIndex, templateName))
            {
                return true;
            }
        }

        return false;
    }

    public bool MatchesActorMessage(uint actorId)
    {
        for (var i = 0; i < _actorBreakpoints.Count; i++)
        {
            if (_actorBreakpoints[i].ActorId == actorId)
            {
                return true;
            }
        }

        return false;
    }
}
