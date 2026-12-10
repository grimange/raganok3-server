using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ro3Emu.Panel;

public sealed partial class PanelSite
{
    private string? Rap2Name(PanelRap2Catalog catalog, long? key) => key is not > 0 ? null :
        _backend is IPanelRap2Names native ? native.Rap2Name(catalog, key.Value) : Rap2PackagedNames.Name(catalog, key.Value);

    private static long? Number(JsonObject fields, string key) =>
        fields[key] is JsonValue value && value.TryGetValue<long>(out long id) ? id : null;

    private static string? Actor(JsonObject fields, string key) =>
        fields[key] is JsonValue value && value.TryGetValue<string>(out var id) && Rap2Id(id, out _) ? id : null;

    private static JsonNode? Copy(JsonElement? value) => value.HasValue ? JsonNode.Parse(value.Value.GetRawText()) : null;

    private JsonNode? Rap2Sample(JsonElement? value)
    {
        var node = Copy(value);
        if (node is JsonObject sample)
            sample["names"] = new JsonObject
            {
                ["scene"] = Rap2Name(PanelRap2Catalog.Map, Number(sample, "scene")),
                ["career"] = Rap2Name(PanelRap2Catalog.Job, Number(sample, "career")),
                ["mainHand"] = Rap2Name(PanelRap2Catalog.Item, Number(sample, "mainHand")),
            };
        return node;
    }

    private JsonNode?[] Rap2Events(JsonElement[]? events)
    {
        var rows = events?.Select(e => Copy(e)).ToArray() ?? [];
        // Phase 2.5 retained the selected monster's template at hunt end. Walk back within that hunt,
        // matching its exact actor ID. Do not carry a label across a hunt or travel boundary.
        var templates = new Dictionary<string, long?>(StringComparer.Ordinal);
        foreach (var row in rows.OfType<JsonObject>())
        {
            if (row["facts"] is not JsonObject facts) continue;
            if (row["kind"]?.ToString() == "hunt-ended") Remember(Actor(facts, "id"), Number(facts, "template"));
            Remember(Actor(facts, "target"), Number(facts, "targetTemplate"));
            if (facts["effects"] is JsonArray effects)
                foreach (var e in effects.OfType<JsonObject>()) Remember(Actor(e, "recipient"), Number(e, "recipientTemplate"));
        }
        // Conflicting identities within a retained attachment make inference unsafe even when one hunt is closer.
        void Remember(string? actor, long? template)
        {
            if (actor is null || template is not > 0) return;
            if (templates.TryGetValue(actor, out var previous) && previous != template) templates[actor] = null;
            else templates[actor] = template;
        }
        string? hunted = null;
        long? huntedTemplate = null;
        for (int i = rows.Length - 1; i >= 0; i--)
        {
            if (rows[i] is not JsonObject row || row["facts"] is not JsonObject f ||
                row["kind"] is not JsonValue kindValue || !kindValue.TryGetValue<string>(out var kind)) continue;

            var names = new JsonObject();
            row["names"] = names;
            void Label(string key, PanelRap2Catalog catalog) => Add(key, Rap2Name(catalog, Number(f, key)));
            void Add(string key, string? label)
            {
                if (!string.IsNullOrWhiteSpace(label)) names[key] = label;
            }
            foreach (var key in new[] { "source", "leader", "peer", "killer", "target" })
                if (Actor(f, key) is not null && f[key + "Name"] is JsonValue text && text.TryGetValue<string>(out var observedName))
                    Add(key, observedName);

            switch (kind)
            {
                case "hunt-ended":
                    hunted = Actor(f, "id");
                    huntedTemplate = Number(f, "template");
                    Add("id", Rap2Name(PanelRap2Catalog.Monster, huntedTemplate));
                    break;
                case "native-hit":
                case "native-party-hit":
                case "native-charge-approach":
                case "native-ranged-impact":
                case "native-priest-impact":
                    Label("skillId", PanelRap2Catalog.Skill);
                    Label("skill", PanelRap2Catalog.Skill);
                    var target = Actor(f, "target");
                    var template = Number(f, "targetTemplate");
                    if (template is null && target is not null && target == hunted && templates.GetValueOrDefault(target) == huntedTemplate)
                        template = huntedTemplate;
                    string? name = Rap2Name(PanelRap2Catalog.Monster, template);
                    Add("target", name);
                    if (f["effects"] is JsonArray effects)
                        foreach (var effect in effects.OfType<JsonObject>())
                        {
                            long? recipientTemplate = Number(effect, "recipientTemplate");
                            string? recipient = Rap2Name(PanelRap2Catalog.Monster, recipientTemplate);
                            if (recipientTemplate is null && target is not null && Actor(effect, "recipient") == target) recipient = name;
                            if (recipient is not null) effect["recipientName"] = recipient;
                        }
                    break;
                case "native-job-progress": Label("career", PanelRap2Catalog.Job); break;
                case "native-job-advancement":
                    Label("from", PanelRap2Catalog.Job);
                    Label("to", PanelRap2Catalog.Job);
                    break;
                case "native-gear-equipped":
                    Label("entry", PanelRap2Catalog.Item);
                    Label("previous", PanelRap2Catalog.Item);
                    Label("slot", PanelRap2Catalog.Slot);
                    break;
                case "native-quest-delivered": Label("task", PanelRap2Catalog.Quest); break;
                case "native-defeat":
                    Label("scene", PanelRap2Catalog.Map);
                    Label("skillId", PanelRap2Catalog.Skill);
                    Label("attacker", PanelRap2Catalog.Monster);
                    break;
                case "native-revive":
                case "native-kafra-travel":
                case "native-field-portal":
                    hunted = null;
                    huntedTemplate = null;
                    Label("scene", PanelRap2Catalog.Map);
                    Label("next", PanelRap2Catalog.Map);
                    break;
            }
        }
        return rows;
    }
}
