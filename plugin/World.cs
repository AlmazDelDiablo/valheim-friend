using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace ValheimBot
{
    public partial class Bot
    {
        readonly List<(float t, string text)> messages = new List<(float, string)>();
        void Remember(string msg)
        {
            messages.Add((Time.time, Localization.instance.Localize(msg)));
            if (messages.Count > 6) messages.RemoveAt(0);
        }
        string MessagesSince(float t) => string.Join("; ", messages.Where(m => m.t >= t).Select(m => m.text).Distinct());

        // Непрочитанное из чата, команда chat отдаёт и очищает.
        readonly List<object> chat = new List<object>();
        void Hear(string name, string id, string text)
        {
            chat.Add(new { from = name, id, text = Localization.instance.Localize(text) });
            if (chat.Count > 30) chat.RemoveAt(0);
        }

        static float R(float v) => (float)Math.Round(v, 1);
        static float[] V(Vector3 v) => new[] { (float)Math.Round(v.x, 2), (float)Math.Round(v.y, 2), (float)Math.Round(v.z, 2) };
        static string Name(GameObject g) => Utils.GetPrefabName(g);
        static string Name(ItemDrop.ItemData i) => i.m_dropPrefab ? i.m_dropPrefab.name : i.m_shared.m_name;
        static float Flat(Vector3 v) => new Vector2(v.x, v.z).magnitude;
        int Count(string item) => P.GetInventory().GetAllItems().Where(i => Name(i) == item).Sum(i => i.m_stack);

        object State()
        {
            var act = new { name = action, status, detail, seconds = R((stack.Count > 0 ? Time.time : actionEnd) - actionStart), defending, ahead = P && ahead.Count > 0 ? ahead.Select(Tell).ToArray() : null };
            var env = EnvMan.instance;
            if (P == null) return new { ok = true, ready = false, where = FejdStartup.instance ? "main menu" : "loading or respawning", chat, action = act };
            return new
            {
                ok = true,
                ready = !P.IsDead() && !P.InCutscene() && !P.IsTeleporting(),
                paused, dead = P.IsDead(),
                hp = R(P.GetHealth()), maxHp = R(P.GetMaxHealth()), stamina = R(P.GetStamina()), maxStamina = R(P.GetMaxStamina()),
                pos = V(P.transform.position), biome = P.GetCurrentBiome().ToString(),
                day = env.GetDay(), time = env.GetDayFraction().ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + (EnvMan.IsNight() ? " night" : " day"),
                sheltered = P.InShelter(), cover = Percent(P.m_coverPercentage) + "%", swimming = P.IsSwimming(), weather = env.GetCurrentEnvironment()?.m_name, raining = EnvMan.IsWet() ? true : (bool?)null, cold = EnvMan.IsCold() || EnvMan.IsFreezing() ? true : (bool?)null, comfort = P.GetComfortLevel(),
                effects = P.GetSEMan().GetStatusEffects().Select(s => Localization.instance.Localize(s.m_name)).ToArray(),
                food = P.GetFoods().Select(f => new { name = f.m_name, minutesLeft = R(f.m_time / 60) }).ToArray(),
                weight = R(P.GetInventory().GetTotalWeight()), maxWeight = R(P.GetMaxCarryWeight()),
                freeSlots = P.GetInventory().GetEmptySlots(),
                inventory = P.GetInventory().GetAllItems().Select(Item).ToArray(),
                threats = Threats(25).Select(e => new { id = Id(e.gameObject), name = Name(e.gameObject), dist = R(Dist(e.gameObject)), hp = R(e.GetHealth()), maxHp = R(e.GetMaxHealth()), stars = e.GetLevel() > 1 ? e.GetLevel() - 1 : (int?)null }).ToArray(),
                messages = messages.Where(m => Time.time - m.t < 60).Select(m => m.text).ToArray(),
                chat, auto, action = act, previous
            };
        }

        static object Item(ItemDrop.ItemData i) => new
        {
            name = Name(i), count = i.m_stack, quality = i.m_quality > 1 ? i.m_quality : (int?)null, equipped = i.m_equipped ? true : (bool?)null,
            food = i.m_shared.m_food > 0 ? R(i.m_shared.m_food) : (float?)null,
            durability = i.m_shared.m_useDurability ? Mathf.RoundToInt(i.GetDurabilityPercentage() * 100) + "%" : null
        };

        // Те, кто сейчас охотится именно на нас.
        IEnumerable<Character> Threats(float radius) => Character.GetAllCharacters()
            .Where(c => c && c != P && !c.IsDead() && c.GetBaseAI() is MonsterAI ai && ai.IsAlerted() && ai.GetTargetCreature() == P
                        && BaseAI.IsEnemy(P, c) && Vector3.Distance(c.transform.position, P.transform.position) < radius)
            .OrderBy(c => Vector3.Distance(c.transform.position, P.transform.position));

        static string Id(GameObject g) => g.GetComponent<ZNetView>()?.GetZDO()?.m_uid.ToString();

        static GameObject Find(JObject a)
        {
            var id = (string)a["id"] ?? throw new Fail("id is required");
            var p = id.Split(':');
            GameObject g = null;
            if (p.Length == 2 && long.TryParse(p[0], out var user) && uint.TryParse(p[1], out var n)) g = ZNetScene.instance.FindInstance(new ZDOID(user, n));
            return g ? g : throw new Fail("no object with id " + id + " nearby");
        }

        static IEnumerable<GameObject> Around(float radius) => ZNetScene.instance.m_instances.Values
            .Where(v => v && v.gameObject != P.gameObject && Vector3.Distance(v.transform.position, P.transform.position) < radius)
            .Select(v => v.gameObject);

        static string Kind(GameObject g)
        {
            if (g.GetComponent<Player>()) return "player";
            if (g.GetComponent<Character>() is Character c && c) return c.IsDead() ? null : BaseAI.IsEnemy(P, c) ? "enemy" : "friendly";
            if (g.GetComponent<TombStone>()) return "grave";
            if (g.GetComponent<ItemDrop>()) return "item";
            if (g.GetComponent<Pickable>() is Pickable k && k) return k.GetPicked() ? null : "pickable";
            if (g.GetComponentInChildren<Container>()) return "container";
            if (g.GetComponent<CraftingStation>()) return "station";
            if (g.GetComponent<Door>()) return "door";
            if (g.GetComponent<Bed>()) return "bed";
            if (g.GetComponent<Fireplace>()) return "fire";
            if (g.GetComponent<Piece>()) return "piece";
            if (g.GetComponent<TreeBase>()) return "tree";
            if (g.GetComponent<TreeLog>()) return "log";
            if (g.GetComponent<MineRock>() || g.GetComponent<MineRock5>()) return "rock";
            if (g.GetComponent<Plant>()) return "plant";
            if (g.GetComponent<Destructible>() is Destructible d && d) return d.m_destructibleType == DestructibleType.Tree ? "tree" : "destructible";
            return g.GetComponentInChildren<Hoverable>() != null ? "interactive" : null;
        }

        // Дальних существ показываем, только если до них есть прямая видимость, чтобы бот не знал лишнего.
        static bool Seen(GameObject g)
        {
            var c = g.GetComponent<Character>();
            if (!c || Vector3.Distance(c.transform.position, P.transform.position) < 15) return true;
            return !Physics.Linecast(P.m_eye.position, c.GetCenterPoint(), LayerMask.GetMask("Default", "static_solid", "terrain", "piece"));
        }

        object Nearby(JObject a)
        {
            float radius = Mathf.Clamp((float?)a["radius"] ?? 40, 1, 60);
            string kind = (string)a["kind"], name = (string)a["name"];
            bool damaged = (bool?)a["damaged"] == true;
            int each = Mathf.Clamp((int?)a["limit"] ?? (kind != null || name != null || damaged ? 15 : 2), 1, 100);
            var groups = Around(radius).Select(g => (g, kind: Kind(g)))
                .Where(x => x.kind != null && (kind == null || x.kind == kind) && (name == null || Name(x.g) == name) && (!damaged || Broken(x.g)) && Seen(x.g))
                .GroupBy(x => (x.kind, name: Name(x.g))).OrderBy(x => x.Key.kind)
                .Select(x => new
                {
                    x.Key.kind, x.Key.name, count = x.Count(),
                    damaged = x.Count(o => Broken(o.g)) is int broken && broken > 0 ? broken : (int?)null,
                    nearest = x.OrderBy(o => Flat(o.g.transform.position - P.transform.position)).Take(each).Select(o => new
                    {
                        id = Id(o.g), dist = R(Flat(o.g.transform.position - P.transform.position)), pos = V(o.g.transform.position),
                        rot = o.kind == "piece" || o.kind == "door" ? Mathf.RoundToInt(o.g.transform.eulerAngles.y) : (int?)null,
                        about = Details(o.g)
                    }).ToArray()
                }).ToArray();
            // Входы в подземелья и руины — не сетевые объекты, поэтому отдельным списком.
            var places = Location.s_allLocations.Where(l => l && Flat(l.transform.position - P.transform.position) < radius + l.m_exteriorRadius)
                .Select(l => new { name = Name(l.gameObject), pos = V(l.transform.position), radius = l.m_exteriorRadius, dungeon = l.m_hasInterior, noBuild = l.m_noBuild }).ToArray();
            return new { ok = true, me = V(P.transform.position), radius, places, groups };
        }

        // Ровные места без деревьев и камней: на глаз модель их по списку объектов не найдёт.
        object Site(JObject a)
        {
            float radius = Mathf.Clamp((float?)a["radius"] ?? 30, 5, 50), size = Mathf.Clamp((float?)a["size"] ?? 6, 2, 20), half = size / 2;
            var me = P.transform.position;
            var blocked = Around(60).Where(g => Kind(g) is string k && k != "enemy" && k != "friendly" && k != "item" && k != "pickable" && k != "player")
                .Select(g => g.transform.position).ToList();
            var spots = new List<(Vector3 at, float slope)>();
            for (float x = -radius; x <= radius; x += 2)
            for (float z = -radius; z <= radius; z += 2)
            {
                var c = new Vector3(me.x + x, 0, me.z + z);
                if (blocked.Any(b => Mathf.Abs(b.x - c.x) < half + 1 && Mathf.Abs(b.z - c.z) < half + 1)) continue;
                float lo = float.MaxValue, hi = float.MinValue;
                for (int i = 0; i < 25; i++)
                {
                    var h = ZoneSystem.instance.GetGroundHeight(c + new Vector3((i % 5 - 2) * half / 2, 0, (i / 5 - 2) * half / 2));
                    lo = Mathf.Min(lo, h); hi = Mathf.Max(hi, h);
                }
                if (lo < ZoneSystem.instance.m_waterLevel + 1) continue;
                var mid = new Vector3(c.x, hi, c.z);
                if (Location.IsInsideNoBuildLocation(mid)) continue; // алтарь в центре мира и подобные места
                if (Physics.CheckBox(mid + Vector3.up * 1.8f, new Vector3(half, 1.5f, half), Quaternion.identity, LayerMask.GetMask("Default", "static_solid", "piece"))) continue;
                spots.Add((new Vector3(c.x, hi, c.z), hi - lo));
            }
            return new { ok = true, size, sites = spots.OrderBy(s => s.slope).Take(4).Select(s => new { center = V(s.at), highestGround = R(s.at.y), heightDifference = Math.Round(s.slope, 2) }).ToArray() };
        }

        object Requirements(Piece.Requirement[] r) => r.Where(q => q.m_resItem && !q.m_upgraderResource && q.GetAmount(1) > 0)
            .ToDictionary(q => q.m_resItem.name, q => Count(q.m_resItem.name) + "/" + q.GetAmount(1));

        static IEnumerable<Recipe> Known() => ObjectDB.instance.m_recipes.Where(r => r && r.m_enabled && r.m_item && P.IsRecipeKnown(r.m_item.m_itemData.m_shared.m_name));

        object Recipes(JObject a) => new
        {
            ok = true,
            recipes = Known().Where(r => a["item"] == null || r.m_item.name == (string)a["item"]).Select(r => new
            {
                item = r.m_item.name, amount = r.m_amount, needs = Requirements(r.m_resources),
                station = r.GetRequiredStation(1) ? Name(r.GetRequiredStation(1).gameObject) : null
            }).ToArray()
        };

        // Габариты заготовки относительно её точки отсчёта, без поворота.
        static object Extent(GameObject prefab)
        {
            var all = prefab.GetComponentsInChildren<MeshFilter>().Where(f => f.sharedMesh).SelectMany(f => Enumerable.Range(0, 8).Select(k =>
            {
                var b = f.sharedMesh.bounds;
                return prefab.transform.InverseTransformPoint(f.transform.TransformPoint(b.center + Vector3.Scale(b.extents, new Vector3((k & 1) * 2 - 1, (k & 2) - 1, (k & 4) / 2 - 1))));
            })).ToList();
            return all.Count == 0 ? null : new { min = V(all.Aggregate(Vector3.Min)), max = V(all.Aggregate(Vector3.Max)) };
        }

        // Точки крепления нужны модели, чтобы состыковать детали.
        object Pieces(JObject a)
        {
            var tables = P.GetInventory().GetAllItems().Select(i => i.m_shared.m_buildPieces).Where(t => t).Distinct().ToList();
            if (tables.Count == 0) throw new Fail("no hammer in the inventory");
            bool all = ZoneSystem.instance.GetGlobalKey(GlobalKeys.AllPiecesUnlocked);
            var one = (string)a["piece"];
            return new
            {
                ok = true,
                pieces = tables.SelectMany(t => t.m_pieces).Select(g => g.GetComponent<Piece>())
                    .Where(p => p && p.m_enabled && !p.m_repairPiece && (all || P.m_knownRecipes.Contains(p.m_name)) && (one == null || p.name == one))
                    .Select(p =>
                    {
                        var snaps = new List<Transform>();
                        if (one != null) p.GetSnapPoints(snaps);
                        return new
                        {
                            piece = p.name, needs = Requirements(p.m_resources),
                            station = p.m_craftingStation ? Name(p.m_craftingStation.gameObject) : null,
                            snapPoints = one != null ? snaps.Select(s => V(s.localPosition)).ToArray() : null,
                            bounds = one != null ? Extent(p.gameObject) : null, onlyOnGround = p.m_groundOnly ? true : (bool?)null, notOnWood = p.m_notOnWood ? true : (bool?)null
                        };
                    }).ToArray()
            };
        }
    }
}
