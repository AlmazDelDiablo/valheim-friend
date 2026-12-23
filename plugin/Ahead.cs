using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace ValheimBot
{
    // Решения о пути до того, как персонаж упёрся: срезать прыжком, обойти помеху или врага, остановиться у обрыва.
    public partial class Bot
    {
        List<Hurdle> ahead = new List<Hurdle>(); // что ждёт на ближайшем отрезке, видно модели в state

        static int Solid => Character.s_groundRayMask; // всё, на чём игра разрешает стоять
        static bool UnderRoof(Vector3 feet) => Cover.IsUnderRoof(feet + Vector3.up);
        static bool Shallow(Vector3 ground) => ground.y > ZoneSystem.instance.m_waterLevel - 1.2f;

        static string Sort(Collider c)
        {
            if (c.GetComponent<Heightmap>()) return "ground";
            if (c.GetComponentInParent<Door>() is Door d && d && d.m_nview && d.m_nview.IsValid() && d.m_nview.GetZDO().GetInt(ZDOVars.s_state) == 0) return "door";
            if (c.GetComponentInParent<Fireplace>()) return "fire"; // через костёр не прыгаем
            if (c.GetComponentInParent<ZNetView>() is ZNetView v && v && Kind(v.gameObject) == "tree") return "tree"; // деревца обходим
            return c.GetComponentInParent<Piece>() is Piece p && p && p.GetComponentInChildren<AutoJumpLedge>() ? "ladder" : null;
        }

        // Высоту меняют навык прыжка и эффекты вроде зелий, цену — снаряжение и эффекты. Формулы те же, что в игре.
        static float JumpSpeed()
        {
            var v = Vector3.up * P.m_jumpForce * (1 + 0.4f * P.GetSkills().GetSkillFactor(Skills.SkillType.Jump));
            P.GetSEMan().ApplyStatusEffectJumpMods(ref v);
            return v.y;
        }

        static float JumpCost()
        {
            float cost = P.m_jumpStaminaUsage * (1 - P.GetEquipmentMovementModifier() + P.GetEquipmentJumpStaminaModifier());
            P.GetSEMan().ModifyJumpStaminaUsage(cost, ref cost);
            return Mathf.Max(1, cost * Game.m_moveStaminaRate);
        }

        // Бежим рывками и всегда держим запас: на прыжки впереди, на работу, на бой, если рядом враг.
        // На нуле силы не восстанавливаются, пока жмёшь бег, поэтому снова бежим, только отдышавшись.
        bool sprinting, wary;
        bool Sprint(float keep)
        {
            float floor = Mathf.Max(keep * P.GetMaxStamina(), ahead.Count(h => h.What == "jump") * JumpCost() + 5);
            return sprinting = P.GetStamina() > (sprinting ? floor : Mathf.Min(floor + 0.25f * P.GetMaxStamina(), 0.95f * P.GetMaxStamina()));
        }

        static bool EnemyNear() => Character.GetAllCharacters().Any(c => c && !c.IsDead() && c.GetBaseAI() is MonsterAI && BaseAI.IsEnemy(P, c)
            && Vector3.Distance(c.transform.position, P.transform.position) < 30 && Seen(c.gameObject));


        // На какую высоту запрыгнем с запасом 25 см; 0 — сейчас прыгать нельзя.
        static float JumpTop() => P.IsEncumbered() ? 0 : JumpSpeed() * JumpSpeed() / (2 * Physics.gravity.magnitude) - 0.25f;
        static int JumpsLeft() => (int)((P.GetStamina() - 5) / JumpCost()); // уставший прыгает ниже

        // Прыгаем с разбега: к краю препятствия ноги уже должны быть выше него.
        void Leap()
        {
            var h = ahead.FirstOrDefault(x => x.What == "jump");
            if (h == null || !P.IsOnGround()) return;
            float lead = Flat(P.m_body.linearVelocity) * RiseTime(h.Height, JumpSpeed(), Physics.gravity.magnitude);
            if (Flat(h.At - P.transform.position) > Mathf.Clamp(lead, 0.5f, 3)) return;
            jump = true;
            ahead.Remove(h);
        }

        void MindTheDrop()
        {
            var h = ahead.FirstOrDefault(x => x.What == "drop");
            if (h != null && Flat(h.At - P.transform.position) < 1.5f && FallDamage(h.Height) > P.GetHealth() * 0.4f)
                throw new Fail($"stopped at the edge of a {h.Height:0} m drop at {P.transform.position}: the fall would cost {FallDamage(h.Height):0} of {P.GetHealth():0} hp and no way around was seen");
        }

        // Правит путь и возвращает, что на нём останется.
        List<Hurdle> Foresee(Vector3 from, List<Vector3> path, Vector3 goal)
        {
            wary = EnemyNear();
            var foes = new List<Hurdle>();
            if (doing != "fight" && !defending) foes = Evade(from, path, goal);
            if (foes.All(f => f.Plan != "going around")) Cut(from, path, goal); // срезая, вернулись бы к врагу
            var found = Scan(from, path, 25, out _);
            var bad = found.FirstOrDefault(h => h.Stops);
            if (bad != null)
            {
                if (bad.What != "door" && bad.What != "unknown" && Sidestep(from, path, bad)) found = Scan(from, path, 25, out _);
                foreach (var h in found.Where(h => h.Stops)) h.Plan = h.What == "door" ? "open it" : Flat(h.At - goal) < 2.5f ? "this is the goal or right next to it" : "no way around seen from here, will look again closer";
            }
            var last = path[path.Count - 1];
            if (!found.Any(h => h.Stops) && Flat(last - goal) > 4) found.Add(new Hurdle { What = "deadend", At = last, Dist = Length(path), Plan = $"the way ends here, {Flat(last - goal):0} m short: water, cliff or wall; choose another point" });
            foreach (var h in found.Where(h => h.What == "jump")) h.Plan = "jump over or onto it";
            return foes.Concat(found).OrderBy(h => h.Dist).ToList();
        }

        // Врагов, которые нас ещё не заметили, обходим стороной, если крюк небольшой. С напавшими разбирается Reflex.
        static List<Hurdle> Evade(Vector3 from, List<Vector3> path, Vector3 goal)
        {
            const float near = 12;
            var foes = new List<Hurdle>();
            foreach (var c in Character.GetAllCharacters())
            {
                if (!c || c.IsDead() || !(c.GetBaseAI() is MonsterAI) || !BaseAI.IsEnemy(P, c) || Vector3.Distance(c.transform.position, from) > 50 || !Seen(c.gameObject)) continue;
                if (Gap(from, path, c.transform.position, out var along, out _) >= near) continue;
                foes.Add(new Hurdle { What = "enemy", Who = c, At = c.transform.position, Dist = along, Plan = c.GetBaseAI().GetTargetCreature() == P ? "it already hunts me, will fight when it comes close" : "passing close, no short way around" });
            }
            var first = foes.Where(f => Flat(f.At - goal) > near && f.Who.GetBaseAI().GetTargetCreature() != P).OrderBy(f => f.Dist).FirstOrDefault(); // к цели рядом с врагом всё равно идти
            if (first == null) return foes;
            float Closest(List<Vector3> way) => foes.Min(f => Gap(from, way, f.At, out _, out _));
            float safe = Closest(path) + 3, shortest = Length(path) + 30;
            var across = Vector3.Cross(Vector3.up, new Vector3(goal.x - from.x, 0, goal.z - from.z).normalized);
            List<Vector3> best = null, a = new List<Vector3>(), b = new List<Vector3>();
            foreach (var side in new[] { 14f, -14f, 20f, -20f })
            {
                var via = first.At + across * side;
                via.y = ZoneSystem.instance.GetGroundHeight(via);
                if (!Shallow(via) || !Reaches(from, via, a, 3) || !Reaches(via, goal, b, 3)) continue;
                var way = a.Concat(b).ToList();
                if (Length(way) >= shortest || Closest(way) < safe) continue;
                shortest = Length(way); best = way;
            }
            if (best == null) return foes;
            path.Clear(); path.AddRange(best);
            foreach (var f in foes.Where(f => f.Who.GetBaseAI().GetTargetCreature() != P)) f.Plan = "going around";
            return foes;
        }

        static object Tell(Hurdle h)
        {
            var g = h.Who ? h.Who.gameObject : h.Obj ? h.Obj.GetComponentInParent<ZNetView>()?.gameObject ?? h.Obj.gameObject : null;
            return new
            {
                what = h.What, name = g ? Name(g) : null, id = g ? Id(g) : null, dist = R(Flat(h.At - P.transform.position)), pos = V(h.At),
                height = h.Height > 0 ? R(h.Height) : (float?)null, plan = h.Plan
            };
        }

        // Дальше навмеш и физика ещё не загружены, поэтому вперёд смотрим отрезками.
        static Vector3 Leg(Vector3 from, Vector3 goal)
        {
            var way = goal - from; way.y = 0;
            if (way.magnitude <= 40) return goal;
            goal = from + way.normalized * 40;
            goal.y = ZoneSystem.instance.GetGroundHeight(goal);
            return goal;
        }

        // Взгляд на дорогу без движения: что решит плагин и какие объекты лежат вдоль пути.
        object Ahead(JObject a)
        {
            var from = P.transform.position;
            Vector3 goal;
            if (a["id"] != null) goal = Find(a).transform.position;
            else
            {
                goal = a["x"] != null || a["z"] != null ? new Vector3(Num(a, "x"), 0, Num(a, "z")) : from + new Vector3(P.m_lookDir.x, 0, P.m_lookDir.z).normalized * 30;
                goal.y = ZoneSystem.instance.GetGroundHeight(goal);
            }
            var leg = Leg(from, goal);
            float width = Mathf.Clamp((float?)a["width"] ?? 5, 1, 20);
            var path = new List<Vector3>();
            bool reaches = Reaches(from, leg, path), mapped = path.Count > 0;
            var through = reaches ? null : DoorOnWay(from, leg);
            if (through != null) Pathfinding.instance.GetPath(from, through.Value.front, path, Pathfinding.AgentType.HumanoidAvoidWater);
            if (path.Count == 0) path.Add(leg);
            var found = P.IsSwimming() ? new List<Hurdle>() : Foresee(from, path, through?.front ?? leg);
            var beside = Around(60).Select(g => (g, kind: Kind(g), gap: Gap(from, path, g.transform.position, out var along, out var side), along, side))
                .Where(x => x.kind != null && x.kind != "piece" && x.gap < width && Seen(x.g)).OrderBy(x => x.along).ToList();
            return new
            {
                ok = true, me = V(from), goal = V(goal), straight = R(Flat(goal - from)), lookedAhead = R(Flat(leg - from)), length = R(Length(path)),
                clear = (reaches || Flat(path[path.Count - 1] - leg) < 2) && !found.Any(h => h.Stops),
                door = through == null ? null : new { id = Id(through.Value.door.gameObject), name = Name(through.Value.door.gameObject), front = V(through.Value.front) },
                note = mapped ? null : "the game is still mapping this area, ask again in a few seconds",
                onTheWay = found.Select(Tell).ToArray(),
                straightLine = Scan(from, new List<Vector3> { leg }, 25, out _).Select(Tell).ToArray(), // почему не напрямик
                canJumpOnto = Mathf.Round(JumpTop() * 100) / 100,
                more = beside.Count > 25 ? beside.Count - 25 : (int?)null,
                beside = beside.Take(25).Select(x => new { id = Id(x.g), x.kind, name = Name(x.g), along = R(x.along), side = Mathf.Abs(x.side) < 0.5f ? "on the path" : $"{R(Mathf.Abs(x.side))} m {(x.side > 0 ? "right" : "left")}", about = Details(x.g) }).ToArray()
            };
        }
    }
}
