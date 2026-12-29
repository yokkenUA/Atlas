namespace Atlas
{
    using GameHelper.Utils;
    using ImGuiNET;
    using Newtonsoft.Json;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Numerics;

    // Factions → Recruitment outposts → "Abilities" tab: every troop ability (ConquerorsTroopProperties,
    // json/conqabilities.json from gen_conqabilities.py, icons/FeatureIcon*.png). Ticking an ability marks
    // every not-yet-done outpost whose troop has it, exactly like ticking the troop itself (ring, route,
    // hop pill, off-screen pointer). Several ticked abilities = outposts with ANY of them.
    public sealed partial class Atlas
    {
        private sealed class ConqAbility
        {
            public string Id { get; init; }
            public string Name { get; init; }
            public string Desc { get; init; }
            public string Icon { get; init; }
        }

        private List<ConqAbility> conqAbilities;
        private bool conqAbilitiesTried;

        private List<ConqAbility> ConqAbilities()
        {
            if (conqAbilities != null || conqAbilitiesTried)
                return conqAbilities;
            conqAbilitiesTried = true;
            try
            {
                var path = Path.Join(DllDirectory, "json", "conqabilities.json");
                conqAbilities = JsonConvert.DeserializeObject<List<ConqAbility>>(File.ReadAllText(path)) ?? new();
            }
            catch (Exception ex)
            {
                this.Logger.Warning("Conquerors ability data failed to load: " + ex.Message);
            }
            return conqAbilities;
        }

        private bool HasWantedAbility(ConqTroop t)
        {
            if (t == null || Settings.RecruitWantedAbilities is not { Count: > 0 } w)
                return false;
            foreach (var p in t.Props)
                if (w.Contains(p))
                    return true;
            return false;
        }

        private void ToggleWantedAbility(string id)
        {
            Settings.RecruitWantedAbilities ??= new List<string>();
            if (!Settings.RecruitWantedAbilities.Remove(id))
                Settings.RecruitWantedAbilities.Add(id);
            recruitNextRefresh = 0;   // re-mark the atlas now
        }

        private void DrawAbilityIcon(string icon, float size)
        {
            if (TryGetIcon(DllDirectory, icon, out var ptr, out _, out _) && ptr != IntPtr.Zero)
                ImGui.Image(ptr, new Vector2(size, size));
            else
                ImGui.Dummy(new Vector2(size, size));
        }

        private void DrawAbilityTable()
        {
            var abilities = ConqAbilities();
            if (abilities is not { Count: > 0 })
            {
                ImGui.TextDisabled(this.L("atlas.recruit_abil_none", "Ability data (conqabilities.json) not loaded."));
                return;
            }
            Hint("atlas.recruit_abil_hint", "Tick an ability to mark every outpost whose troop has it, like ticking the troop (several = any of them). Hover an ability for the troops that have it.");

            // Per ability: outposts of troops with it (not done), how many are open, and those troop names.
            var onAtlas = new Dictionary<string, int>(StringComparer.Ordinal);
            var open = new Dictionary<string, int>(StringComparer.Ordinal);
            var troopsOnAtlas = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
            foreach (var o in recruitOutposts)
            {
                if (o.Troop == null || o.State == AtlasNodeState.CompletedBase)
                    continue;
                foreach (var p in o.Troop.Props)
                {
                    onAtlas[p] = onAtlas.GetValueOrDefault(p) + 1;
                    if (o.State == AtlasNodeState.AccessibleNow)
                        open[p] = open.GetValueOrDefault(p) + 1;
                    if (!troopsOnAtlas.TryGetValue(p, out var set))
                        troopsOnAtlas[p] = set = new SortedSet<string>(StringComparer.CurrentCultureIgnoreCase);
                    set.Add(o.Troop.Name);
                }
            }

            var rows = abilities.OrderByDescending(a => onAtlas.GetValueOrDefault(a.Id))
                .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

            float fs = ImGui.GetFontSize();
            var tflags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.ScrollY
                | ImGuiTableFlags.Resizable | ImGuiTableFlags.SizingStretchProp;
            if (!ImGui.BeginTable("##recruit_abilities", 4, tflags, new Vector2(0f, fs * 20f)))
                return;
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn(this.L("atlas.recruit_col_ability", "Ability"), ImGuiTableColumnFlags.WidthStretch, 2.4f);
            ImGui.TableSetupColumn(this.L("atlas.recruit_col_count", "On atlas"), ImGuiTableColumnFlags.WidthStretch, 0.7f);
            ImGui.TableSetupColumn(this.L("atlas.recruit_state_open", "open"), ImGuiTableColumnFlags.WidthStretch, 0.6f);
            ImGui.TableSetupColumn(this.L("atlas.recruit_col_troops", "Troops on atlas"), ImGuiTableColumnFlags.WidthStretch, 3.4f);
            ImGui.TableHeadersRow();

            var dim = new Vector4(0.6f, 0.6f, 0.62f, 1f);
            float icon = ImGui.GetFrameHeight();
            ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(2f, 0f));
            foreach (var a in rows)
            {
                int n = onAtlas.GetValueOrDefault(a.Id);
                bool ticked = Settings.RecruitWantedAbilities?.Contains(a.Id) == true;
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.PushID("ab:" + a.Id);
                bool v = ticked;
                if (ImGui.Checkbox("##w", ref v))
                    ToggleWantedAbility(a.Id);
                ImGui.SameLine();
                DrawAbilityIcon(a.Icon, icon);
                ImGui.SameLine();
                if (n == 0 && !ticked)
                    ImGui.PushStyleColor(ImGuiCol.Text, dim);
                if (ImGui.Selectable(a.Name + "##n", ticked, ImGuiSelectableFlags.None))
                    ToggleWantedAbility(a.Id);
                if (n == 0 && !ticked)
                    ImGui.PopStyleColor();
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(a.Desc + "\n\n" + this.L("atlas.recruit_abil_troops", "Troops with it:") + "\n"
                        + string.Join("\n", AbilityTroopNames(a.Id)));
                ImGui.PopID();

                ImGui.TableNextColumn();
                if (n > 0) ImGui.TextUnformatted(n.ToString(CultureInfo.InvariantCulture)); else ImGui.TextColored(dim, "0");
                ImGui.TableNextColumn();
                int op = open.GetValueOrDefault(a.Id);
                if (op > 0) ImGui.TextColored(new Vector4(0.55f, 0.85f, 0.45f, 1f), op.ToString(CultureInfo.InvariantCulture));
                else ImGui.TextColored(dim, "—");
                ImGui.TableNextColumn();
                if (troopsOnAtlas.TryGetValue(a.Id, out var names))
                    ImGui.TextWrapped(string.Join(", ", names));
                else
                    ImGui.TextColored(dim, "—");
            }
            ImGui.PopStyleVar();
            ImGui.EndTable();
        }

        // Every troop (by name, all tiers) that has the ability, from the troop data.
        private IEnumerable<string> AbilityTroopNames(string id)
        {
            if (conqByRow == null)
                return Array.Empty<string>();
            return conqByRow.Values.Where(t => t.Name != null && Array.IndexOf(t.Props, id) >= 0)
                .Select(t => t.Name).Distinct().OrderBy(s => s, StringComparer.CurrentCultureIgnoreCase);
        }
    }
}
