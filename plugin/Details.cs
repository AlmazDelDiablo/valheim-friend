using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace ValheimBot
{
    // Всё, что движок знает об объекте, погоде и местности. Человек понимает это с одного взгляда, модели нужны числа.
    public partial class Bot
    {
        static int Percent(float part) => Mathf.RoundToInt(Mathf.Clamp01(part) * 100);
        static float Health(GameObject g) => g.GetComponent<WearNTear>() is WearNTear w && w ? w.GetHealthPercentage() : 1;
        static bool Broken(GameObject g) => Health(g) < 0.99f && g.GetComponent<Piece>() is Piece p && p && p.IsPlacedByPlayer(); // руины мира не считаем

        static Dictionary<string, object> Details(GameObject g)
        {
            var d = new Dictionary<string, object>();
            void Set(string key, object value) { if (value != null) d[key] = value; }
            void Flag(string key, bool on) { if (on) d[key] = true; }
            var zdo = g.GetComponent<ZNetView>().GetZDO();

            if (g.GetComponent<WearNTear>() is WearNTear w && w)
            {
                Set("health", Percent(w.GetHealthPercentage()));
                var support = w.GetSupportColorValue();
                Set("support", support < 0 ? "ground" : Percent(support) + "%");
                bool open = w.m_noRoofWear && !w.m_haveRoof;
                Flag("exposedToRain", open);
                Flag("gettingWet", open && EnvMan.IsWet());
            }
            if (g.GetComponent<Piece>() is Piece piece && piece)
            {
                Flag("mine", piece.IsCreator());
                if (piece.GetComfort() > 0) Set("comfort", piece.GetComfort());
            }
            if (g.GetComponentInChildren<Fireplace>() is Fireplace f && f)
            {
                Set("burning", f.IsBurning());
                if (!f.m_infiniteFuel) { Set("fuel", R(zdo.GetFloat(ZDOVars.s_fuel)) + "/" + f.m_maxFuel); Set("fuelItem", f.m_fuelItem ? f.m_fuelItem.name : null); }
                Flag("smokeOrGroundBlocks", f.m_blocked);
                Flag("wet", f.m_wet);
            }
            if (g.GetComponentInChildren<Smelter>() is Smelter s && s)
            {
                if (s.m_maxFuel > 0) { Set("fuel", R(s.GetFuel()) + "/" + s.m_maxFuel); Set("fuelItem", s.m_fuelItem ? s.m_fuelItem.name : null); }
                if (s.m_maxOre > 0) Set("queue", s.GetQueueSize() + "/" + s.m_maxOre);
                Set("ready", s.GetProcessedQueueSize());
                Set("accepts", s.m_conversion.Select(c => c.m_from.name + "->" + c.m_to.name).ToArray());
                Flag("needsRoof", s.m_requiresRoof && !s.m_haveRoof);
                Flag("smokeBlocked", s.m_blockedSmoke);
            }
            if (g.GetComponentInChildren<CookingStation>() is CookingStation k && k)
            {
                var slots = new List<string>();
                for (int i = 0; i < k.m_slots.Length; i++)
                {
                    k.GetSlot(i, out var item, out var time, out var status, out _);
                    if (item != "") slots.Add($"{item} {status} {time:0}s");
                }
                Set("slots", slots.Count + "/" + k.m_slots.Length);
                Set("cooking", slots);
                Set("accepts", k.m_conversion.Select(c => c.m_from.name + "->" + c.m_to.name).ToArray());
                Flag("noFire", k.m_requireFire && !k.IsFireLit());
            }
            if (g.GetComponentInChildren<Fermenter>() is Fermenter r && r)
            {
                Set("status", r.GetStatus().ToString());
                if (r.GetStatus() == Fermenter.Status.Fermenting) Set("minutesLeft", R((float)(r.m_fermentationDuration - r.GetFermentationTime()) / 60));
            }
            if (g.GetComponentInChildren<Beehive>() is Beehive b && b) Set("honey", b.GetHoneyLevel() + "/" + b.m_maxHoney);
            if (g.GetComponent<Plant>() is Plant p && p) { Set("status", p.GetStatus().ToString()); Set("grown", Percent((float)p.TimeSincePlanted() / p.GetGrowTime())); }
            if (g.GetComponent<CraftingStation>() is CraftingStation cs && cs)
            {
                Set("level", cs.GetLevel());
                Set("usable", cs.CheckUsable(P, false)); // крыша, стены и огонь, если они нужны
            }
            if (g.GetComponent<Door>() is Door door && door) Set("open", zdo.GetInt(ZDOVars.s_state) != 0);
            if (g.GetComponent<Bed>() is Bed bed && bed) { Set("mySpawn", bed.IsCurrent()); Set("owner", bed.GetOwnerName()); }
            if (g.GetComponentInChildren<Container>() is Container box && box && g.GetComponent<Piece>() is Piece built && built && built.IsPlacedByPlayer()
                && box.CheckAccess(Game.instance.GetPlayerProfile().GetPlayerID()) && PrivateArea.CheckAccess(g.transform.position, 0, false))
            {
                // В свои сундуки игрок уже заглядывал и помнит, что там. Найденные в мире надо открыть.
                Set("content", box.GetInventory().GetAllItems().GroupBy(Name).ToDictionary(x => x.Key, x => x.Sum(i => i.m_stack)));
                Set("freeSlots", box.GetInventory().GetEmptySlots());
            }
            if (g.GetComponent<Character>() is Character c && c)
            {
                Set("hp", R(c.GetHealth())); Set("maxHp", R(c.GetMaxHealth()));
                if (c.GetLevel() > 1) Set("stars", c.GetLevel() - 1);
                Set("faction", c.GetFaction().ToString());
                Flag("boss", c.IsBoss()); Flag("tamed", c.IsTamed()); Flag("staggering", c.IsStaggering());
                if (c.GetBaseAI() is BaseAI ai && ai) { Flag("alerted", ai.IsAlerted()); Flag("huntsMe", ai.GetTargetCreature() == P); }
                if (g.GetComponent<Tameable>() is Tameable t && t) { if (!c.IsTamed()) Set("tameness", t.GetTameness()); Flag("hungry", t.IsHungry()); }
            }
            if (g.GetComponent<ItemDrop>() is ItemDrop drop && drop) { Set("stack", drop.m_itemData.m_stack); if (drop.m_itemData.m_quality > 1) Set("quality", drop.m_itemData.m_quality); }
            if (g.GetComponent<Pickable>() is Pickable pick && pick && pick.m_itemPrefab) Set("gives", pick.m_itemPrefab.name);
            float full = g.GetComponent<TreeBase>() is TreeBase tb && tb ? tb.m_health : g.GetComponent<TreeLog>() is TreeLog tl && tl ? tl.m_health
                : g.GetComponent<Destructible>() is Destructible de && de && !g.GetComponent<Piece>() ? de.m_health : 0;
            if (full > 0)
            {
                Set("health", Percent(zdo.GetFloat(ZDOVars.s_health, full) / full));
                Set("bestTool", ToolFor(g) is ItemDrop.ItemData tool ? Name(tool) : "none");
            }
            else if (g.GetComponent<MineRock>() || g.GetComponent<MineRock5>()) Set("bestTool", ToolFor(g) is ItemDrop.ItemData tool ? Name(tool) : "none");
            Set("hint", Hint(g));
            return d;
        }

        // Подсказка при наведении: табличка, портал, торговец и всё, для чего выше нет отдельных полей.
        static string Hint(GameObject g)
        {
            if (g.GetComponent<CraftingStation>()) return null; // издали игра пишет только «слишком далеко»
            string text, name;
            try
            {
                if (!(g.GetComponentInChildren<Hoverable>() is Hoverable h)) return null;
                text = h.GetHoverText(); name = Localization.instance.Localize(h.GetHoverName() ?? "");
            }
            catch (Exception) { return null; } // подсказка необязательна, из-за неё не теряем остальной ответ
            var lines = Regex.Replace(text ?? "", "<.*?>", "").Split('\n').Select(l => l.Trim()).Where(l => l != "" && l[0] != '[' && l != name).ToArray();
            return lines.Length == 0 ? null : string.Join("; ", lines);
        }

        // Редко меняющееся держим отдельно от state, чтобы не раздувать каждый ответ.
        object Info()
        {
            var env = EnvMan.instance;
            var raid = RandEventSystem.instance.GetCurrentRandomEvent();
            return new
            {
                ok = true,
                skills = P.GetSkills().GetSkillList().Where(s => s.m_level >= 1).OrderByDescending(s => s.m_level).ToDictionary(s => s.m_info.m_skill.ToString(), s => R(s.m_level)),
                armor = R(P.GetBodyArmor()),
                windToDegrees = Mathf.RoundToInt(Quaternion.LookRotation(env.GetWindDir()).eulerAngles.y), wind = R(env.GetWindIntensity()),
                raid = raid == null ? null : new { name = raid.m_name, center = V(raid.m_pos) },
                spawnPoint = Game.instance.GetPlayerProfile().HaveCustomSpawnPoint() ? V(Game.instance.GetPlayerProfile().GetCustomSpawnPoint()) : null,
                players = ZNet.instance.GetPlayerList().Where(p => p.m_characterID != ZNet.instance.LocalPlayerCharacterID)
                    .Select(p => new { name = p.m_name, pos = p.m_publicPosition ? V(p.m_position) : null }).ToArray(),
                knownBiomes = P.m_knownBiome.ToArray(), trophies = P.m_trophies.ToArray()
            };
        }

        // Рельеф: высота земли относительно ног, строки с севера на юг, столбцы с запада на восток.
        object Terrain(JObject a)
        {
            int radius = Mathf.Clamp((int?)a["radius"] ?? 20, 2, 60), step = Mathf.Clamp((int?)a["step"] ?? 4, 1, 20);
            step = Mathf.Max(step, Mathf.CeilToInt(radius / 15f));
            var me = P.transform.position;
            var rows = new List<string>();
            for (int z = radius; z >= -radius; z -= step)
            {
                var row = new List<string>();
                for (int x = -radius; x <= radius; x += step)
                {
                    var h = ZoneSystem.instance.GetGroundHeight(new Vector3(me.x + x, 0, me.z + z));
                    row.Add(h < ZoneSystem.instance.m_waterLevel ? "~" : Mathf.RoundToInt(h - me.y).ToString());
                }
                rows.Add(string.Join(" ", row));
            }
            return new { ok = true, me = V(me), radius, step, waterLevel = R(ZoneSystem.instance.m_waterLevel), rowsNorthToSouth = rows };
        }

        // Карта: метки и биомы только открытой части, как на миникарте игрока.
        object Map(JObject a)
        {
            if (Game.m_noMap || !Minimap.instance) throw new Fail("the map is disabled in this world");
            int radius = Mathf.Clamp((int?)a["radius"] ?? 1000, 100, 10000), step = Mathf.Max(50, radius / 12);
            var me = P.transform.position;
            var rows = new List<string>();
            for (int z = radius / step; z >= -radius / step; z--)
            {
                var row = "";
                for (int x = -radius / step; x <= radius / step; x++)
                {
                    var at = new Vector3(me.x + x * step, 0, me.z + z * step);
                    row += x == 0 && z == 0 ? '@' : !Minimap.instance.IsExplored(at) ? '?' : WorldGenerator.instance.GetHeight(at) < ZoneSystem.instance.m_waterLevel ? '~' : Letter(WorldGenerator.instance.GetBiome(at));
                }
                rows.Add(row);
            }
            return new
            {
                ok = true, me = V(me), step, legend = "@ me, ? unexplored, ~ water, M Meadows, B BlackForest, S Swamp, H Mountain, P Plains, I Mistlands, A AshLands, N DeepNorth",
                rowsNorthToSouth = rows,
                pins = Minimap.instance.m_pins.Where(p => p.m_type != Minimap.PinType.None && p.m_type != Minimap.PinType.Ping && p.m_type != Minimap.PinType.Shout)
                    .OrderBy(p => Flat(p.m_pos - me)).Take(40)
                    .Select(p => new { type = p.m_type.ToString(), name = Localization.instance.Localize(p.m_name ?? ""), pos = V(p.m_pos), dist = R(Flat(p.m_pos - me)) }).ToArray()
            };
        }

        static char Letter(Heightmap.Biome b)
        {
            switch (b)
            {
                case Heightmap.Biome.Meadows: return 'M';
                case Heightmap.Biome.BlackForest: return 'B';
                case Heightmap.Biome.Swamp: return 'S';
                case Heightmap.Biome.Mountain: return 'H';
                case Heightmap.Biome.Plains: return 'P';
                case Heightmap.Biome.Mistlands: return 'I';
                case Heightmap.Biome.AshLands: return 'A';
                case Heightmap.Biome.DeepNorth: return 'N';
                default: return '~';
            }
        }
    }
}
