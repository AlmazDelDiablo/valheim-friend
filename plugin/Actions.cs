using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Mod = HitData.DamageModifier;

namespace ValheimBot
{
    // Каждое действие — корутина с шагом в тик физики. Ошибка — исключение Fail с причиной, понятной модели.
    public partial class Bot
    {
        IEnumerator Command(string cmd, JObject a)
        {
            switch (cmd)
            {
                case "goto": return Goto(a);
                case "gather": return a["id"] != null ? Take(Find(a)) : Gather(Need(a, "item"), (int?)a["count"] ?? 1, Mathf.Clamp((float?)a["radius"] ?? 50, 1, 60), (bool?)a["nearBuildings"] == true);
                case "fight": return Fight(Enemy(a));
                case "eat": return Eat(Need(a, "item"));
                case "equip": return Equip(Have(Need(a, "item")));
                case "craft": return Craft(Need(a, "item"), (int?)a["count"] ?? 1);
                case "repair": return a["id"] != null ? Fix(Find(a)) : a["radius"] != null ? FixAll(Mathf.Clamp((float)a["radius"], 1, 60)) : Repair();
                case "chores": return Chores(Mathf.Clamp((float?)a["radius"] ?? 20, 1, 60));
                case "plan": return Plan(a);
                case "say": return Say(a);
                case "transfer": return Transfer(Find(a), (string)a["put"], (string)a["take"], (int?)a["count"] ?? int.MaxValue);
                case "use": return Use(Find(a), (string)a["item"]);
                case "build": return Build(a);
                case "look": return Turn(a["id"] != null ? Find(a).transform.position : new Vector3(Num(a, "x"), (float?)a["y"] ?? 0, Num(a, "z")), a["y"] != null);
                case "remove": return Remove(Find(a));
                default: return null;
            }
        }

        static string Need(JObject a, string key) => (string)a[key] ?? throw new Fail(key + " is required");
        static float Num(JObject a, string key) => (float?)a[key] ?? throw new Fail(key + " is required");
        static ItemDrop.ItemData Have(string item) => P.GetInventory().GetAllItems().FirstOrDefault(i => Name(i) == item) ?? throw new Fail("no " + item + " in the inventory");
        static Character Enemy(JObject a)
        {
            var c = Find(a).GetComponent<Character>();
            return c && c != P && !c.IsPlayer() && !c.IsTamed() ? c : throw new Fail("this is not something to fight");
        }

        static IEnumerator Wait(float seconds) { for (float t = Time.time + seconds; Time.time < t;) yield return null; }

        // ---------- движение ----------

        static Vector3 Closest(GameObject g, Vector3 from)
        {
            Vector3 best = g.transform.position; float bd = float.MaxValue;
            foreach (var c in g.GetComponentsInChildren<Collider>())
            {
                if (!c.enabled || c.isTrigger) continue;
                var p = c is MeshCollider m && !m.convex ? c.bounds.ClosestPoint(from) : c.ClosestPoint(from);
                var d = (p - from).sqrMagnitude;
                if (d < bd) { bd = d; best = p; }
            }
            return best;
        }

        static float Dist(GameObject g) { var c = P.GetCenterPoint(); return Vector3.Distance(Closest(g, c), c); }

        static void Look(Vector3 at)
        {
            var d = (at - P.m_eye.position).normalized;
            var flat = new Vector3(d.x, 0, d.z);
            if (flat.sqrMagnitude < 0.0001f) return;
            P.m_lookYaw = Quaternion.LookRotation(flat);
            P.m_lookPitch = -Mathf.Asin(d.y) * Mathf.Rad2Deg;
            P.UpdateEyeRotation();
            P.m_lookDir = P.m_eye.forward;
        }

        // Смотреть в сторону точки, не опуская голову: игрок видит то же, что камера бота.
        static Vector3 LevelWith(Vector3 at) => new Vector3(at.x, P.m_eye.position.y - 0.3f, at.z);

        static bool Deep(Vector3 at) => ZoneSystem.instance.GetGroundHeight(at, out var h) && h < ZoneSystem.instance.m_waterLevel - 1.2f
            && P.transform.position.y < ZoneSystem.instance.m_waterLevel + 1.5f; // выше воды — мост или пристань

        static bool Burns(Vector3 at) => EffectArea.IsPointInsideArea(at + Vector3.up * 0.5f, EffectArea.Type.Burning, 0.45f);

        // Когда пути нет и бот идёт напрямик, на дороге может оказаться очаг: сворачиваем в ближайшую сторону, где не горит.
        void SkirtFire()
        {
            if (move == Vector3.zero || !Burns(P.transform.position + P.m_lookYaw * move.normalized * 0.6f)) return;
            foreach (var turn in new[] { 40, -40, 80, -80, 120, -120, 180 })
            {
                var way = Quaternion.Euler(0, turn, 0) * move.normalized;
                if (Burns(P.transform.position + P.m_lookYaw * way * 0.6f)) continue;
                move = way; run = false;
                return;
            }
        }

        bool DeepWaterAhead()
        {
            if (move == Vector3.zero || P.IsSwimming()) return false;
            var fwd = P.m_lookYaw * move.normalized;
            return Deep(P.transform.position + fwd * 1.5f);
        }

        static float Length(List<Vector3> path) { float d = 0; for (int i = 1; i < path.Count; i++) d += Vector3.Distance(path[i - 1], path[i]); return d; }

        // Стена между точками. Смотрим выше мебели, она мешает только встать на неё.
        static bool Wall(Vector3 a, Vector3 b) => Physics.Linecast(a + Vector3.up * 1.3f, b + Vector3.up * 1.3f, LayerMask.GetMask("piece"));

        // Навмеш привязывает недостижимую цель к ближайшей точке, часто снаружи за стеной, поэтому конец пути проверяем сами.
        static bool Reaches(Vector3 from, Vector3 to, List<Vector3> path, float within = 2)
        {
            if (!Pathfinding.instance.GetPath(from, to, path, Pathfinding.AgentType.HumanoidAvoidWater) || path.Count == 0) return false;
            var end = path[path.Count - 1];
            return Flat(end - to) < within && !Wall(end, to);
        }

        // Середина закрытой створки у пола: точка отсчёта у одних дверей в центре, у других в углу.
        static Vector3 Doorway(Door d)
        {
            var c = d.GetComponentsInChildren<Collider>().Where(x => x.enabled && !x.isTrigger).Select(x => x.bounds).DefaultIfEmpty(new Bounds(d.transform.position, Vector3.zero))
                .Aggregate((x, y) => { x.Encapsulate(y); return x; });
            return new Vector3(c.center.x, c.min.y + 0.1f, c.center.z);
        }

        // Закрытая дверь для навмеша — стена. Ищем ту, через которую путь до цели короче всего.
        static (Door door, Vector3 front)? DoorOnWay(Vector3 from, Vector3 to, float shortest = float.MaxValue, float within = 2)
        {
            (Door, Vector3)? best = null;
            if (shortest < Flat(to - from)) return null; // короче прямой не бывает
            var path = new List<Vector3>();
            foreach (var door in Around(40).Select(g => g.GetComponent<Door>()).Where(d => d && d.m_nview.GetZDO().GetInt(ZDOVars.s_state) == 0))
                foreach (var side in new[] { door.transform.forward * 1.3f, door.transform.forward * -1.3f })
                {
                    var c = Doorway(door);
                    if (!Reaches(from, c + side, path, 1.2f)) continue;
                    float length = Length(path);
                    if (length > shortest || !Reaches(c - side, to, path, within)) continue;
                    length += Length(path);
                    if (length < shortest) { shortest = length; best = (door, c + side); }
                }
            return best;
        }

        // Проснувшись на кровати, бот стоит вне карты проходов. Ищем рядом пол, с которого дорога к цели есть.
        static Vector3? FloorNear(Vector3 pos, Vector3 goal)
        {
            var path = new List<Vector3>();
            foreach (var r in new[] { 1f, 1.5f, 2f, 2.5f, 3f })
                for (int i = 0; i < 12; i++)
                {
                    var at = pos + Quaternion.Euler(0, i * 30, 0) * Vector3.forward * r;
                    if (Wall(pos, at) || Burns(at)) continue;
                    if (Reaches(at, goal, path) || DoorOnWay(at, goal) != null) return at;
                }
            return null;
        }

        IEnumerator Walk(Func<Vector3> goal, Func<bool> there, float timeout = 60, bool nearestIsFine = false)
        {
            var path = new List<Vector3>();
            int i = 0, stuck = 0, doors = 0, shore = 0;
            bool steppedDown = false;
            float end = Time.time + timeout, replan = 0, check = Time.time + 0.75f, side = 0, sideUntil = 0;
            var mark = P.transform.position;
            var camp = mark; float campSince = Time.time, tick = Time.time;
            while (!there())
            {
                var pos = P.transform.position;
                // Прыжки у стены выглядят как движение, поэтому отдельно следим, что за 10 секунд ушли хотя бы на 3 метра.
                if (Vector3.Distance(pos, camp) > 3 || Time.time - tick > 1) { camp = pos; campSince = Time.time; }
                tick = Time.time;
                if (Time.time - campSince > 10) throw new Fail($"no progress for 10 s at {pos}, {Flat(goal() - pos):0} m from the goal: no way in from here");
                if (Time.time > end) throw new Fail($"did not arrive in {timeout:0} s, now at {pos}");
                if (P.IsEncumbered() && P.GetStamina() < 5) throw new Fail("overloaded: too heavy to walk, put something away");
                if (Time.time > replan + (P.IsOnGround() || P.IsSwimming() ? 0 : 2)) // в прыжке путь не пересматриваем
                {
                    replan = Time.time + 2;
                    var g = Leg(pos, goal());
                    var agent = P.IsSwimming() ? Pathfinding.AgentType.Humanoid : Pathfinding.AgentType.HumanoidAvoidWater;
                    bool reached = Reaches(pos, g, path);
                    // Через дверь, если иначе никак или крюк большой. Из-под крыши выходим, даже если дальше путь виден не до конца.
                    if (!P.IsSwimming() && doors < 6 && (DoorOnWay(pos, g, reached ? Length(path) - 15 : float.MaxValue)
                        ?? (reached || !P.InShelter() ? null : DoorOnWay(pos, g, within: 20))) is (Door way1, Vector3 front))
                    {
                        doors++;
                        yield return Walk(() => front, () => Flat(front - P.transform.position) < 0.8f, 40);
                        if (way1) yield return PassDoor(way1);
                        replan = 0; mark = P.transform.position; check = Time.time + 0.75f;
                        continue;
                    }
                    if (!reached && !steppedDown && P.InShelter() && FloorNear(pos, g) is Vector3 floor)
                    {
                        steppedDown = true; replan = 0;
                        yield return Straight(floor, 3);
                        continue;
                    }
                    if (!Pathfinding.instance.GetPath(pos, g, path, agent)) { path.Clear(); path.Add(g); replan = Time.time + 0.5f; }
                    if (P.IsSwimming()) ahead.Clear(); else ahead = Foresee(pos, path, g);
                    i = 0;
                }
                while (i < path.Count - 1 && Flat(path[i] - pos) < 0.7f) i++;
                var next = path[i];
                if (i == path.Count - 1 && Flat(next - pos) < 0.7f) next = goal(); // путь кончился раньше цели
                next.y = pos.y + 1.6f;
                Look(next);
                move = Vector3.forward;
                run = Flat(goal() - pos) > 6 && Sprint(wary || doing == "gather" ? 0.5f : 0.25f);
                Leap();
                MindTheDrop();
                if (DeepWaterAhead()) { shore++; if (shore > 60) throw new Fail($"deep water ahead at {pos}, go around"); }

                if (Time.time > check)
                {
                    if (Flat(pos - mark) < 0.35f)
                    {
                        stuck++;
                        if (nearestIsFine && stuck > 1 && Flat(goal() - pos) < 2 && Mathf.Abs(goal().y - pos.y) < 2 && !Wall(pos, goal())) yield break; // точка занята мебелью, ближе не подойти
                        if (stuck > 14) throw new Fail($"stuck at {pos}");
                        // Закрытая дверь для навмеша — стена, поэтому, упёршись, проверяем, нет ли её рядом.
                        var door = stuck % 4 == 3 ? ClosedDoor(stuck > 4 ? 8 : 3) : null;
                        if (door) { yield return PassDoor(door); replan = 0; pos = P.transform.position; }
                        else { jump = !P.InShelter(); if (stuck > 1 || !jump) { side = stuck % 2 == 0 ? 1 : -1; sideUntil = Time.time + 0.6f; } }
                    }
                    else if (stuck > 0) stuck--;
                    mark = pos; check = Time.time + 0.75f;
                }
                if (Time.time < sideUntil) move = new Vector3(side, 0, 0.3f);
                yield return null;
            }
        }

        static Door ClosedDoor(float radius) => Around(radius).Select(g => g.GetComponent<Door>())
            .Where(d => d && d.m_nview.GetZDO().GetInt(ZDOVars.s_state) == 0).OrderBy(d => Dist(d.gameObject)).FirstOrDefault();

        IEnumerator PassDoor(Door door)
        {
            var c = Doorway(door);
            var side = door.transform.forward * Mathf.Sign(Vector3.Dot(door.transform.forward, P.transform.position - c));
            yield return Straight(c + side * 1.2f, 4);
            Look(LevelWith(c));
            door.Interact(P, false, false);
            yield return Wait(0.6f);
            yield return Straight(c - side * 1.8f, 4);
            // Закрываем за собой, чтобы в дом не зашли враги.
            // Пока створка движется, игра не даёт её тронуть, поэтому пробуем несколько раз.
            for (int n = 0; n < 5 && door && Flat(P.transform.position - c) > 1 && door.m_nview.GetZDO().GetInt(ZDOVars.s_state) != 0; n++) { door.Interact(P, false, false); yield return Wait(0.5f); }
        }

        IEnumerator Straight(Vector3 to, float timeout)
        {
            for (float end = Time.time + timeout; Flat(to - P.transform.position) > 0.3f && Time.time < end;)
            {
                Look(LevelWith(to));
                move = Vector3.forward;
                yield return null;
            }
        }

        IEnumerator Turn(Vector3 at, bool tilt = false) { Look(tilt ? at : LevelWith(at)); yield return Wait(0.5f); }

        IEnumerator Goto(JObject a)
        {
            if (a["id"] != null)
            {
                var g = Find(a);
                float r = (float?)a["range"] ?? 2;
                yield return Walk(() => g ? g.transform.position : throw new Fail("target disappeared"), () => g && Dist(g) < r, 180);
            }
            else
            {
                float? y = (float?)a["y"];
                var p = new Vector3(Num(a, "x"), y ?? 0, Num(a, "z"));
                float r = (float?)a["range"] ?? 1.5f, len = Flat(p - P.transform.position);
                if (len > 1000) throw new Fail("too far, go in steps under 1000 m");
                yield return Walk(() => { p.y = y ?? ZoneSystem.instance.GetGroundHeight(p); return p; },
                    () => Flat(p - P.transform.position) < r && (y == null || Mathf.Abs(p.y - P.transform.position.y) < 1), (y == null ? 30 : 60) + len, true);
                if (Flat(p - P.transform.position) >= r) { detail = $"the spot itself is occupied, stopped {Flat(p - P.transform.position):0.0} m from it at {P.transform.position}"; yield break; }
            }
            detail = "arrived at " + P.transform.position;
        }

        // ---------- снаряжение, бой ----------

        IEnumerator Equip(ItemDrop.ItemData i)
        {
            if (!i.IsEquipable()) throw new Fail(Name(i) + " cannot be equipped");
            while (P.InAttack()) yield return null;
            if (!i.m_equipped) P.UseItem(P.GetInventory(), i, true);
            for (float t = Time.time + 5; !i.m_equipped;)
            {
                if (Time.time > t) throw new Fail("could not equip " + Name(i));
                yield return null;
            }
        }

        static float Factor(Mod m)
        {
            switch (m)
            {
                case Mod.Immune: case Mod.Ignore: return 0;
                case Mod.VeryResistant: return 0.25f;
                case Mod.Resistant: return 0.5f;
                case Mod.SlightlyResistant: return 0.75f;
                case Mod.SlightlyWeak: return 1.25f;
                case Mod.Weak: return 1.5f;
                case Mod.VeryWeak: return 2;
                default: return 1;
            }
        }

        static float Damage(ItemDrop.ItemData i, HitData.DamageModifiers m)
        {
            var d = i.GetDamage();
            return d.m_blunt * Factor(m.m_blunt) + d.m_slash * Factor(m.m_slash) + d.m_pierce * Factor(m.m_pierce) + d.m_chop * Factor(m.m_chop)
                 + d.m_pickaxe * Factor(m.m_pickaxe) + d.m_fire * Factor(m.m_fire) + d.m_frost * Factor(m.m_frost)
                 + d.m_lightning * Factor(m.m_lightning) + d.m_poison * Factor(m.m_poison) + d.m_spirit * Factor(m.m_spirit);
        }

        // Лучшее оружие или инструмент против цели, кулаки тоже считаются. null — нечем.
        // shortcut: только ближний бой, лук добавить, когда понадобится охота на оленей и летающих.
        static ItemDrop.ItemData BestTool(HitData.DamageModifiers m, int tier) => P.GetInventory().GetAllItems()
            .Where(i => i.IsWeapon() && i.m_shared.m_itemType != ItemDrop.ItemData.ItemType.Bow && i.m_shared.m_itemType != ItemDrop.ItemData.ItemType.Torch && (!i.m_shared.m_useDurability || i.m_durability > 0))
            .Append(P.m_unarmedWeapon.m_itemData)
            .Where(i => i.m_shared.m_toolTier >= tier && Damage(i, m) > 0)
            .OrderByDescending(i => Damage(i, m)).FirstOrDefault();

        IEnumerator Wield(ItemDrop.ItemData w)
        {
            if (P.GetCurrentWeapon() == w) yield break;
            if (w != P.m_unarmedWeapon.m_itemData) { yield return Equip(w); yield break; }
            while (P.InAttack()) yield return null;
            P.UnequipItem(P.GetRightItem());
            if (P.GetCurrentWeapon() != w) P.UnequipItem(P.m_leftItem);
        }

        static float Reach(ItemDrop.ItemData w) => Mathf.Max(1, w.m_shared.m_attack.m_attackRange - 0.4f);

        void Swing(float keep = 0)
        {
            if (!P.InAttack() && P.GetStamina() > P.GetCurrentWeapon().m_shared.m_attack.m_attackStamina + keep * P.GetMaxStamina()) attack = true;
        }

        IEnumerator Fight(Character target)
        {
            string who = Name(target.gameObject);
            float end = Time.time + 60;
            bool tired = false;
            while (target && !target.IsDead())
            {
                if (Time.time > end) throw new Fail("could not finish " + who + " in 60 s");
                if (defending && Dist(target.gameObject) > 15) yield break; // отбились, гнаться за отступившим незачем
                var e = Threats(5).OrderByDescending(t => t.InAttack()).FirstOrDefault() ?? target; // сначала тот, кто замахнулся, потом ближайший
                // Против двоих уходим раньше: следующий размен ударами может стать последним.
                if (P.GetHealthPercentage() < 0.3f * Mathf.Clamp(Threats(8).Count(), 1, 2)) { yield return Flee(); throw new Fail($"retreated from {who}, hp {P.GetHealth():0}"); }
                var w = BestTool(e.m_damageModifiers, 0) ?? throw new Fail("no weapon works against " + Name(e.gameObject));
                if (P.GetCurrentWeapon() != w) yield return Wield(w);
                var shield = P.GetInventory().GetAllItems().FirstOrDefault(i => i.m_shared.m_itemType == ItemDrop.ItemData.ItemType.Shield && i.m_durability > 0);
                if (shield != null && !shield.m_equipped && !w.IsTwoHanded()) yield return Equip(shield);
                if (!e) continue;

                float d = Dist(e.gameObject);
                if (d > 8)
                {
                    yield return Walk(() => e ? e.transform.position : P.transform.position, () => !e || e.IsDead() || Dist(e.gameObject) < 6 || Time.time > end || Threats(5).Any() || defending && Dist(e.gameObject) > 15);
                    continue;
                }
                Look(e.GetCenterPoint());
                // Не бьём до полного изнеможения: силы нужны на блок. Выдохлись — держимся на расстоянии, пока не восстановимся.
                tired = P.GetStamina() < (tired ? 0.45f * P.GetMaxStamina() : w.m_shared.m_attack.m_attackStamina + 10);
                bool incoming = e.InAttack() && d < 5 && !P.InAttack();
                if (incoming && e.GetMaxHealth() > 300 && P.GetStamina() > 30) { move = Vector3.right; dodge = true; }
                else if (incoming && P.GetStamina() > 10) block = true;
                else if (incoming || tired && d < 4) move = Vector3.back;
                else if (tired) move = Vector3.zero;
                else if (d > Reach(w)) { move = Vector3.forward; run = d > 4 && P.GetStamina() > 20; }
                else Swing();
                yield return null;
            }
            detail = "killed " + who;
        }

        IEnumerator Flee()
        {
            float turn = 0;
            var course = Vector3.zero;
            for (float end = Time.time + 20; Time.time < end;)
            {
                var foes = Threats(25).ToList();
                if (foes.Count == 0) yield break;
                var away = foes.Aggregate(Vector3.zero, (s, f) => s + (P.transform.position - f.transform.position).normalized);
                if (Time.time > turn)
                {
                    turn = Time.time + 0.5f;
                    float open = -1;
                    // Бежим туда, где дальше всего нет помех: прямо от врагов, а если там тупик, то наискосок.
                    foreach (var angle in new[] { 0, 30, -30, 60, -60, 90, -90 })
                    {
                        var dir = Quaternion.Euler(0, angle, 0) * new Vector3(away.x, 0, away.z).normalized;
                        var found = Scan(P.transform.position, new List<Vector3> { P.transform.position + dir * 12 }, 12, out _);
                        float free = found.FirstOrDefault(h => h.Stops)?.Dist ?? 12;
                        if (free <= open) continue;
                        open = free; course = dir; ahead = found;
                        if (free >= 12) break;
                    }
                }
                Look(P.m_eye.position + course);
                move = Vector3.forward;
                run = Sprint(0.05f);
                Leap();
                if (ahead.Any(h => h.Stops) && Time.time % 2 < 0.02f) jump = true; // свободной стороны нет, пробуем перескочить
                yield return null;
            }
        }

        IEnumerator Eat(string item)
        {
            var i = Have(item);
            if (i.m_shared.m_itemType != ItemDrop.ItemData.ItemType.Consumable) throw new Fail(item + " is not edible");
            int before = Count(item); float t = Time.time;
            P.UseItem(P.GetInventory(), i, true);
            yield return Wait(0.5f);
            if (Count(item) == before) throw new Fail("not eaten: " + MessagesSince(t));
            detail = "ate " + item;
        }

        // ---------- добыча ----------

        static bool Has(DropTable t, string item) => t != null && t.m_drops.Any(d => d.m_item && d.m_item.name == item);

        // Источник ищем по таблицам добычи самой игры, поэтому список деревьев и камней вести не надо.
        static bool Yields(GameObject g, string item)
        {
            if (!g) return false;
            if (g.GetComponent<ItemDrop>() is ItemDrop i && i) return Name(g) == item && !i.IsPiece();
            if (g.GetComponent<Piece>()) return false; // постройки не ломаем
            if (g.GetComponent<Pickable>() is Pickable k && k) return !k.GetPicked() && k.m_itemPrefab && k.m_itemPrefab.name == item;
            if (g.GetComponent<TreeBase>() is TreeBase t && t) return Has(t.m_dropWhenDestroyed, item) || Yields(t.m_logPrefab, item);
            if (g.GetComponent<TreeLog>() is TreeLog l && l) return Has(l.m_dropWhenDestroyed, item) || Yields(l.m_subLogPrefab, item);
            if (g.GetComponent<MineRock>() is MineRock r && r) return Has(r.m_dropItems, item);
            if (g.GetComponent<MineRock5>() is MineRock5 r5 && r5) return Has(r5.m_dropItems, item);
            return g.GetComponent<DropOnDestroyed>() is DropOnDestroyed o && o && Has(o.m_dropWhenDestroyed, item)
                || g.GetComponent<Destructible>() is Destructible s && s && Yields(s.m_spawnWhenDestroyed, item);
        }

        static ItemDrop.ItemData ToolFor(GameObject g)
        {
            if (g.GetComponent<TreeBase>() is TreeBase t && t) return BestTool(t.m_damageModifiers, t.m_minToolTier);
            if (g.GetComponent<TreeLog>() is TreeLog l && l) return BestTool(l.m_damages, l.m_minToolTier);
            if (g.GetComponent<MineRock>() is MineRock r && r) return BestTool(r.m_damageModifiers, r.m_minToolTier);
            if (g.GetComponent<MineRock5>() is MineRock5 r5 && r5) return BestTool(r5.m_damageModifiers, r5.m_minToolTier);
            return g.GetComponent<Destructible>() is Destructible d && d ? BestTool(d.m_damages, d.m_minToolTier) : null;
        }

        static bool ByHand(GameObject g) => g.GetComponent<ItemDrop>() || g.GetComponent<Pickable>();

        IEnumerator Gather(string item, int count, float radius, bool nearBuildings)
        {
            if (!ObjectDB.instance.GetItemPrefab(item)) throw new Fail("unknown item " + item);
            int start = Count(item);
            var home = P.transform.position;
            var skip = new HashSet<GameObject>();
            while (Count(item) - start < count)
            {
                detail = $"{Count(item) - start}/{count} {item}";
                if (P.IsEncumbered()) throw new Fail(detail + ", overloaded");
                var all = Around(60).Where(g => !skip.Contains(g) && Flat(g.transform.position - home) < radius && Yields(g, item)).ToList();
                // Падающий ствол и сам топор ломают стены, поэтому у построек не рубим.
                var homes = nearBuildings ? new List<Vector3>() : Around(60).Where(g => g.GetComponent<Piece>() is Piece p && p && p.IsPlacedByPlayer()).Select(g => g.transform.position).ToList();
                bool Risky(GameObject g) => homes.Any(h => Flat(h - g.transform.position) < (g.GetComponent<TreeBase>() ? 18 : 4));
                var target = all.Where(g => ByHand(g) || ToolFor(g) != null && !Risky(g))
                    .OrderBy(g => Vector3.Distance(g.transform.position, P.transform.position) - (ByHand(g) ? 10 : 0)).FirstOrDefault();
                if (!target)
                {
                    yield return Wait(1.5f); // добыча появляется не сразу после падения дерева
                    if (Around(60).Any(g => !skip.Contains(g) && Flat(g.transform.position - home) < radius && Yields(g, item) && ByHand(g))) continue;
                    if (all.Any(g => ToolFor(g) != null && Risky(g))) throw new Fail($"{detail}: only sources next to buildings are left, working there would damage them; go elsewhere or use nearBuildings=true");
                    throw new Fail(all.Count > 0 ? $"{detail}: {Name(all[0])} is here but no suitable tool" : $"{detail}: no reachable source within {radius} m, explore elsewhere");
                }
                string why = null;
                // Неудача с одним источником не отменяет всё действие: пропускаем его и берём следующий.
                yield return Try(() => Take(target), w => why = w);
                if (why != null) { skip.Add(target); Logger.LogInfo("gather: skip source, " + why); }
                if (skip.Count > 8) throw new Fail($"{detail}: gave up, last reason: {why}");
            }
            detail = $"{Count(item) - start} {item}";
        }

        // Топор бьёт и по стене на пути, а её износ легко принять за удачный удар.
        static bool BehindPiece(GameObject g) => Physics.Linecast(P.GetCenterPoint(), Closest(g, P.GetCenterPoint()), out var hit, LayerMask.GetMask("piece"))
            && !hit.collider.transform.IsChildOf(g.transform);

        IEnumerator Take(GameObject g)
        {
            if (!g) yield break; // предмет мог подобраться сам, пока до него дошла очередь
            if (ByHand(g))
            {
                yield return Walk(() => g ? g.transform.position : P.transform.position, () => !g || Dist(g) < 1.7f, 40);
                if (!g) yield break;
                Look(LevelWith(g.transform.position));
                var k = g.GetComponent<Pickable>();
                // Только что выпавший предмет игра отдаёт не сразу, пробуем несколько раз.
                for (int n = 0; n < 4 && g && !(k && k.GetPicked()); n++) { P.Interact(g, false, false); yield return Wait(0.6f); }
                if (g && (k ? !k.GetPicked() : true))
                {
                    if (P.GetInventory().GetEmptySlots() == 0) throw new Fail("inventory full");
                    throw new Fail("could not pick up " + Name(g));
                }
                yield break;
            }
            // Попадание видно по прочности цели: износ не годится, топор тупится и о стену. У жил прочность у каждого куска своя, там смотрим на износ. После промахов идём к стволу вплотную: у тонких деревьев коллайдер шире кроны.
            int misses = 0;
            float worn = -1, lastSwing = 0;
            bool rock = g.GetComponent<MineRock>() || g.GetComponent<MineRock5>();
            for (float end = Time.time + 90; g;)
            {
                if (Time.time > end || misses > 8) throw new Fail("could not break " + Name(g));
                var w = ToolFor(g) ?? throw new Fail("no tool for " + Name(g));
                if (P.GetCurrentWeapon() != w) yield return Wield(w);
                if (!g) yield break;
                float mark = rock ? w.m_durability : g.GetComponent<ZNetView>().GetZDO().GetFloat(ZDOVars.s_health, -1);
                if (mark != worn) { worn = mark; misses = 0; }
                bool close = misses > 2 && !g.GetComponent<TreeLog>(); // бревно лежит наклонно, под его серединой до него не достать
                Func<float, bool> near = gap => !g || !BehindPiece(g) && (close ? Flat(g.transform.position - P.transform.position) < 1.1f - gap : Dist(g) < Reach(w) - gap);
                if (!near(0)) yield return Walk(() => g ? g.transform.position : P.transform.position, () => near(0.2f), 40);
                else
                {
                    var top = g.GetComponentInChildren<Collider>() is Collider body && body ? body.bounds.max.y - 0.1f : float.MaxValue; // пень ниже замаха
                    var trunk = g.transform.position; trunk.y = Mathf.Min(trunk.y + 0.8f, top);
                    Look(close ? trunk : Closest(g, P.GetCenterPoint()));
                    Swing(0.25f); // запас на случай врага
                    if (attack && w.m_shared.m_useDurability && Time.time - lastSwing > 1) { lastSwing = Time.time; misses++; }
                }
                yield return null;
            }
        }

        // ---------- станции, сундуки, предметы ----------

        IEnumerator OpenStation(string station)
        {
            var s = Around(50).Select(g => g.GetComponent<CraftingStation>()).Where(x => x && (station == null || x.m_name == station))
                .OrderBy(x => Dist(x.gameObject)).FirstOrDefault() ?? throw new Fail("no station " + Localization.instance.Localize(station ?? "") + " within 50 m");
            yield return Walk(() => s.transform.position, () => s.InUseDistance(P) && Dist(s.gameObject) < 1.8f, 60);
            float t = Time.time;
            Look(LevelWith(s.transform.position));
            s.Interact(P, false, false);
            yield return Wait(0.3f);
            if (P.GetCurrentCraftingStation() != s) throw new Fail("station refused: " + MessagesSince(t));
        }

        IEnumerator Craft(string item, int count)
        {
            var r = Known().FirstOrDefault(x => x.m_item.name == item) ?? throw new Fail(item + " is not a known recipe, see recipes");
            var station = r.GetRequiredStation(1);
            if (station) yield return OpenStation(station.m_name); else InventoryGui.instance.Show(null, 3);
            yield return Wait(0.3f);
            var gui = InventoryGui.instance;
            int start = Count(item);
            for (int n = 0; Count(item) - start < count; n++)
            {
                if (!P.HaveRequirements(r, false, 1)) throw new Fail($"made {Count(item) - start}, not enough materials or station level for {item}");
                if (!P.GetInventory().CanAddItem(r.m_item.gameObject, r.m_amount)) throw new Fail("inventory full");
                int before = Count(item);
                // То же, что делает кнопка «Создать»: материалы и время списывает сама игра.
                gui.m_craftRecipe = r; gui.m_craftUpgradeItem = null; gui.m_craftVariant = 0; gui.m_multiCrafting = false; gui.m_craftTimer = 0;
                for (float t = Time.time + 15; gui.m_craftTimer >= 0;)
                {
                    if (Time.time > t) throw new Fail("crafting did not finish");
                    yield return null;
                }
                if (Count(item) == before) throw new Fail("the game refused to craft " + item);
            }
            gui.Hide();
            detail = $"crafted {Count(item) - start} {item}";
        }

        IEnumerator Repair()
        {
            yield return OpenStation(null);
            int n = 0;
            for (; InventoryGui.instance.HaveRepairableItems() && n < 40; n++) { InventoryGui.instance.RepairOneItem(); yield return Wait(0.3f); }
            InventoryGui.instance.Hide();
            detail = "repaired " + n;
        }

        IEnumerator Transfer(GameObject g, string put, string take, int count)
        {
            var box = g.GetComponentInChildren<Container>() ?? throw new Fail("not a container");
            if (count < 1) throw new Fail("count must be positive");
            yield return Walk(() => g ? g.transform.position : throw new Fail("container disappeared"), () => g && Dist(g) < 1.8f);
            float t = Time.time;
            box.Interact(P, false, false);
            // Сервер передаёт сундук во владение не сразу, до этого его содержимое менять нельзя.
            for (; InventoryGui.instance.m_currentContainer != box || !box.IsOwner();)
            {
                if (Time.time > t + 5) throw new Fail("container did not open: " + MessagesSince(t));
                yield return null;
            }
            int moved = 0;
            if (put != null) moved = Move(P.GetInventory(), box.GetInventory(), put, count);
            if (take != null) moved += Move(box.GetInventory(), P.GetInventory(), take, count);
            yield return Wait(0.3f);
            string content = string.Join(", ", box.GetInventory().GetAllItems().GroupBy(Name).Select(x => x.Key + " " + x.Sum(i => i.m_stack)));
            InventoryGui.instance.Hide();
            detail = $"moved {moved}; container: {(content == "" ? "empty" : content)}";
            if (moved == 0 && (put ?? take) != null) throw new Fail(detail + "; nothing to move or no room");
        }

        static int Move(Inventory from, Inventory to, string item, int count)
        {
            int moved = 0;
            foreach (var i in from.GetAllItems().Where(x => Name(x) == item && !x.m_equipped).ToList())
            {
                int n = Math.Min(count - moved, i.m_stack);
                if (n <= 0 || !to.CanAddItem(i, n)) continue;
                var part = i.Clone(); part.m_stack = n;
                if (!to.AddItem(part)) continue;
                from.RemoveItem(i, n);
                moved += n;
            }
            return moved;
        }

        IEnumerator Use(GameObject g, string item)
        {
            var with = item == null ? null : Have(item);
            yield return Walk(() => g ? g.transform.position : throw new Fail("target disappeared"), () => g && Dist(g) < 1.8f);
            var target = g.GetComponentInChildren<Interactable>() as MonoBehaviour;
            if (!target) throw new Fail(Name(g) + " cannot be used");
            Look(LevelWith(g.transform.position));
            float t = Time.time;
            if (with == null) P.Interact(target.gameObject, false, false);
            else if (!((Interactable)target).UseItem(P, with)) throw new Fail("cannot use " + item + " on it: " + MessagesSince(t));
            yield return Wait(0.7f);
            detail = "used; " + MessagesSince(t);
        }

        // ---------- стройка ----------

        Vector3? buildPos, placedAt;
        bool buildExact, buildSnap;

        // Фонари, знамёна и люстры игра разрешает вешать только на стену или потолок.
        static bool Hangs() => P.m_placementGhost && P.m_placementGhost.GetComponent<Piece>() is Piece p && (p.m_notOnFloor || p.m_inCeilingOnly);

        bool BuildRay(out Vector3 point, out Vector3 normal, out Piece piece, out Heightmap heightmap)
        {
            var pos = buildPos.Value;
            point = pos; normal = Vector3.up; piece = null; heightmap = null;
            bool ground = P.m_placementGhost && P.m_placementGhost.GetComponent<Piece>().m_groundPiece; // мотыга: земля может быть и выше заданной высоты
            float up = ground ? 9f : buildExact ? 0.3f : 2.2f, down = ground ? 18f : buildExact ? 1f : 6f;
            var eye = P.m_eye.position;
            bool hangs = Hangs();
            if (hangs ? Physics.Raycast(eye, pos - eye, out var hit, Vector3.Distance(eye, pos) + 1, P.m_placeRayMask)
                : Physics.Raycast(pos + Vector3.up * up, Vector3.down, out hit, down, ground ? LayerMask.GetMask("terrain") : P.m_placeRayMask))
            {
                point = hit.point; normal = hit.normal;
                piece = hit.collider.GetComponentInParent<Piece>();
                heightmap = hit.collider.GetComponent<Heightmap>();
                // Стекло ничего не держит, но рядом с ним строить можно: опору от соседей посчитает сама игра.
                if (buildExact && !hangs && piece && piece.GetComponent<WearNTear>() is WearNTear w && w && !w.m_supports) { point = pos; normal = Vector3.up; piece = null; }
            }
            else if (!buildExact || hangs) return false;
            return Vector3.Distance(P.m_eye.position, buildExact && !hangs ? pos : point) < P.m_maxPlaceDistance + 1;
        }

        // Высота задана явно: ставим деталь в точку, прилипание к соседям — как в игре, до 0,5 м.
        void AdjustGhost()
        {
            var ghost = P.m_placementGhost;
            if (!ghost || !buildExact || Hangs() || P.m_placementStatus != Player.PlacementStatus.Valid && P.m_placementStatus != Player.PlacementStatus.BlockedbyPlayer) return;
            ghost.transform.position = buildPos.Value;
            var near = new List<Piece>();
            if (buildSnap && P.FindClosestSnapPoints(ghost.transform, 0.5f, out var mine, out var other, near))
                ghost.transform.position += other.position - mine.position;
            var piece = ghost.GetComponent<Piece>();
            P.m_placementStatus = P.IsOverlappingOtherPiece(ghost.transform.position, ghost.transform.rotation, ghost.name, near, piece.m_allowRotatedOverlap) ? Player.PlacementStatus.MoreSpace
                : P.CheckPlacementGhostVSPlayers() ? Player.PlacementStatus.BlockedbyPlayer : Player.PlacementStatus.Valid;
        }

        // Разбирает только то, что построил этот персонаж. Проверки те же, что у игры при разборе молотком.
        IEnumerator Remove(GameObject g)
        {
            var piece = g.GetComponent<Piece>();
            var wear = g.GetComponent<WearNTear>();
            if (!piece || !wear || !piece.m_canBeRemoved) throw new Fail(Name(g) + " cannot be taken apart");
            if (!piece.IsCreator()) throw new Fail(Name(g) + " was not built by this character");
            var hammer = P.GetInventory().GetAllItems().FirstOrDefault(i => i.m_shared.m_buildPieces && i.m_shared.m_buildPieces.m_canRemovePieces && i.m_durability > 0) ?? throw new Fail("no working hammer");
            Func<bool> near = () => !g || Dist(g) < P.m_maxPlaceDistance - 1;
            if (!near()) yield return Walk(() => g ? g.transform.position : P.transform.position, near);
            if (!hammer.m_equipped) yield return Equip(hammer);
            if (!g) yield break;
            Look(g.transform.position);
            float t = Time.time;
            if (!PrivateArea.CheckAccess(g.transform.position) || !P.CheckCanRemovePiece(piece) || !piece.CanBeRemoved()) throw new Fail("the game refused: " + MessagesSince(t));
            string name = Name(g);
            g.GetComponent<IRemoved>()?.OnRemoved();
            wear.Remove();
            P.UseStamina(P.GetBuildStamina());
            yield return Wait(0.5f);
            detail = "took apart " + name;
        }

        IEnumerator Build(JObject a)
        {
            string name = Need(a, "piece");
            if (name == "piece_repair") throw new Fail("use repair id= or repair radius=");
            var pos = new Vector3(Num(a, "x"), (float?)a["y"] ?? P.transform.position.y, Num(a, "z"));
            float rot = (float?)a["rot"] ?? 0;
            var hammer = P.GetInventory().GetAllItems().FirstOrDefault(i => i.m_shared.m_buildPieces && i.m_durability > 0
                && i.m_shared.m_buildPieces.m_pieces.Any(x => x.name == name)) ?? throw new Fail("no working tool that builds " + name);

            yield return Walk(() => pos, () => Flat(pos - P.transform.position) < 3.5f || Vector3.Distance(P.m_eye.position, pos) < P.m_maxPlaceDistance);
            if (!hammer.m_equipped) yield return Equip(hammer);
            for (float t = Time.time + 2; Flat(pos - P.transform.position) < 2f && Time.time < t;)
            {
                Look(new Vector3(pos.x, P.m_eye.position.y, pos.z)); // освобождаем место под деталь
                move = Vector3.back;
                yield return null;
            }
            Look(pos);
            yield return Wait(0.3f);
            var piece = P.m_buildPieces.m_pieces.First(x => x.name == name).GetComponent<Piece>();
            if (!P.SetSelectedPiece(piece)) throw new Fail(name + " is not unlocked yet");
            if (!P.HaveRequirements(piece, Player.RequirementMode.CanBuild)) throw new Fail("not enough materials or no required station nearby for " + name);
            float need = P.GetRightItem().m_shared.m_attack.m_attackStamina;
            for (float t = Time.time + 15; P.GetStamina() < need + 1 && Time.time < t;) yield return null;

            buildPos = pos; buildExact = a["y"] != null; buildSnap = (bool?)a["snap"] != false; placedAt = null;
            P.m_placeRotation = Mathf.RoundToInt(rot / P.m_placeRotationDegrees);
            float begin = Time.time;
            for (int tries = 0; placedAt == null && tries < 3; tries++)
            {
                P.m_placePressedTime = Time.time; // то же, что нажатие кнопки: стоимость, прочность и паузу считает игра
                yield return Wait(0.5f);
            }
            var status = P.m_placementStatus;
            buildPos = null;
            if (placedAt == null) throw new Fail($"not placed ({status}): {MessagesSince(begin)}");
            var v = V(placedAt.Value);
            detail = System.FormattableString.Invariant($"placed {name} at x={v[0]} y={v[1]} z={v[2]} rot={P.m_placeRotation * P.m_placeRotationDegrees}");
        }
    }
}
