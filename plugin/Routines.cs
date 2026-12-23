using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace ValheimBot
{
    // То, что плагин делает сам, без похода в модель за каждым шагом.
    public partial class Bot
    {
        bool auto = true;
        float nextMeal, nextChores;
        object previous; // итог последней команды модели, если после неё плагин занялся хозяйством
        Piece repairing;

        // Выполняет вложенное действие; его неудачу отдаёт в failed и не роняет внешнее.
        IEnumerator Try(Func<IEnumerator> make, Action<string> failed)
        {
            var inner = new Stack<IEnumerator>();
            string why = null;
            try { inner.Push(make()); } catch (Fail f) { why = f.Message; }
            while (inner.Count > 0)
            {
                bool more;
                try { more = inner.Peek().MoveNext(); } catch (Fail f) { why = f.Message; break; }
                if (!more) { inner.Pop(); continue; }
                if (inner.Peek().Current is IEnumerator n) inner.Push(n); else yield return null;
            }
            if (why == null) yield break;
            buildPos = null;
            if (InventoryGui.IsVisible()) InventoryGui.instance.Hide();
            failed(why);
        }

        // Цепочка команд за одно обращение модели. Шаг с optional=true может не получиться, остальные прерывают план.
        IEnumerator Plan(JObject a)
        {
            var steps = (a["steps"] as JArray)?.OfType<JObject>().ToList();
            if (steps == null || steps.Count == 0 || steps.Count != ((JArray)a["steps"]).Count) throw new Fail("steps must be a list of objects like {\"cmd\":\"goto\",\"x\":1,\"z\":2}");
            var log = new List<string>();
            for (int i = 0; i < steps.Count; i++)
            {
                var step = steps[i];
                string cmd = Need(step, "cmd"), why = null;
                if (cmd == "plan") throw new Fail("a plan inside a plan is not supported");
                doing = cmd;
                detail = "";
                yield return Try(() => Command(cmd, step) ?? throw new Fail("unknown command " + cmd), w => why = w);
                log.Add($"{i + 1} {cmd}: {(why == null ? "ok " + detail : "FAILED " + why)}");
                if (why != null && (bool?)step["optional"] != true) throw new Fail($"stopped at step {i + 1} of {steps.Count}. " + string.Join("; ", log));
            }
            detail = string.Join("; ", log);
        }

        IEnumerator Say(JObject a)
        {
            Chat.instance.SendText((bool?)a["shout"] == true ? Talker.Type.Shout : Talker.Type.Normal, Need(a, "text"));
            yield break;
        }

        // Дым в доме убивает за полминуты, модель может не успеть. Выходим из-под крыши и прерываем дело, чтобы не вернуться туда же.
        IEnumerator Escape()
        {
            escaping = true;
            nextChores = Time.time + 300;
            var from = P.transform.position;
            var spots = new List<Vector3>();
            foreach (var r in new[] { 5f, 8f, 12f })
                for (int i = 0; i < 12; i++)
                {
                    var at = from + Quaternion.Euler(0, i * 30, 0) * Vector3.forward * r;
                    at.y = ZoneSystem.instance.GetGroundHeight(at);
                    if (!Deep(at) && !Cover.IsUnderRoof(at + Vector3.up)) spots.Add(at);
                }
            var path = new List<Vector3>();
            foreach (var at in spots)
            {
                if (!Reaches(from, at, path) && DoorOnWay(from, at) == null) continue;
                yield return Walk(() => at, () => Flat(at - P.transform.position) < 1.5f, 25);
                throw new Fail($"left the building because of smoke, hp {P.GetHealth():0}; the smoke needs a way out before going back in");
            }
            // Стоя в костре или на мебели, пути не найти: идём к двери напрямик.
            if (ClosedDoor(8) is Door exit && exit)
            {
                yield return PassDoor(exit);
                if (!Cover.IsUnderRoof(P.GetCenterPoint())) throw new Fail($"left the building because of smoke, hp {P.GetHealth():0}; the smoke needs a way out before going back in");
            }
            throw new Fail($"smoke is hurting me and I see no way out, hp {P.GetHealth():0}");
        }

        // ---------- ремонт построек ----------

        static IEnumerable<GameObject> Damaged(float radius) => Around(radius).Where(g => Broken(g) && PrivateArea.CheckAccess(g.transform.position, 0, false))
            .OrderBy(g => Dist(g));

        static ItemDrop.ItemData Hammer() => P.GetInventory().GetAllItems().FirstOrDefault(i => i.m_shared.m_buildPieces && i.m_shared.m_buildPieces.m_canRemovePieces && i.m_durability > 0);

        IEnumerator Fix(GameObject g)
        {
            var piece = g.GetComponent<Piece>();
            if (!piece || !g.GetComponent<WearNTear>()) throw new Fail(Name(g) + " cannot be repaired with a hammer");
            if (Health(g) >= 0.99f) { detail = Name(g) + " does not need repairs"; yield break; }
            var hammer = Hammer() ?? throw new Fail("no working hammer");
            Func<bool> near = () => !g || Dist(g) < P.m_maxPlaceDistance - 1;
            if (!near()) yield return Walk(() => g ? g.transform.position : P.transform.position, near, 30);
            if (!g) throw new Fail("it is gone");
            if (!hammer.m_equipped) yield return Equip(hammer);
            for (float t = Time.time + 15; P.GetStamina() < P.GetBuildStamina() + 1 && Time.time < t;) yield return null;
            if (!g) throw new Fail("it is gone");
            Look(g.transform.position);
            float begin = Time.time;
            int before = Percent(Health(g));
            repairing = piece; // деталь под прицелом; расход, доступ и сам ремонт считает игра
            try { P.Repair(hammer, null); } finally { repairing = null; }
            for (float t = Time.time + 2; g && Health(g) < 0.99f;)
            {
                if (Time.time > t) throw new Fail("the game did not repair " + Name(g) + ": " + MessagesSince(begin));
                yield return null;
            }
            yield return Wait(P.m_placeDelay); // чаще человек чинить не может
            detail = $"repaired {(g ? Name(g) : "it")}, it was at {before}%";
        }

        IEnumerator FixAll(float radius)
        {
            int done = 0;
            string last = null;
            var skip = new HashSet<GameObject>();
            while (Damaged(radius).FirstOrDefault(x => !skip.Contains(x)) is GameObject g)
            {
                if (Hammer() == null) throw new Fail($"repaired {done}, no working hammer");
                string why = null;
                yield return Try(() => Fix(g), w => why = w);
                skip.Add(g);
                if (why == null) done++; else last = why;
            }
            detail = $"repaired {done} of {skip.Count} damaged pieces" + (last == null ? "" : ", last problem: " + last);
        }

        // ---------- хозяйство ----------

        static bool LowFire(GameObject g) => g.GetComponentInChildren<Fireplace>() is Fireplace f && f && f.m_canRefill && !f.m_infiniteFuel && f.m_fuelItem
            && f.m_nview.GetZDO().GetFloat(ZDOVars.s_fuel) <= 1 && I.Count(f.m_fuelItem.name) > 0;

        static bool Ready(GameObject g) => g.GetComponentInChildren<CookingStation>() is CookingStation c && c && !c.m_addFoodSwitch && c.HaveDoneItem()
            || g.GetComponentInChildren<Beehive>() is Beehive b && b && b.GetHoneyLevel() > 0
            || g.GetComponentInChildren<Fermenter>() is Fermenter f && f && f.GetStatus() == Fermenter.Status.Ready;

        // Топливо и урожай — только у своих построек, чтобы не забирать чужое.
        static IEnumerable<GameObject> Upkeep(float radius) => Around(radius).Where(g => g.GetComponent<Piece>() is Piece p && p && p.IsCreator() && (LowFire(g) || Ready(g))).OrderBy(g => Dist(g));

        IEnumerator Chores(float radius)
        {
            var log = new List<string>();
            var skip = new HashSet<GameObject>();
            while (Upkeep(radius).FirstOrDefault(x => !skip.Contains(x)) is GameObject g)
            {
                string why = null, name = Name(g);
                yield return Try(() => Tend(g), w => why = w);
                skip.Add(g);
                log.Add(why == null ? "tended " + name : name + ": " + why);
            }
            if (Damaged(radius).Any() && Hammer() != null) { yield return FixAll(radius); log.Add(detail); }
            detail = log.Count == 0 ? "nothing to do" : string.Join("; ", log);
        }

        IEnumerator Tend(GameObject g)
        {
            yield return Walk(() => g ? g.transform.position : throw new Fail("it is gone"), () => g && Dist(g) < 1.8f, 30);
            Look(LevelWith(g.transform.position));
            for (int n = 0; n < 10 && g && Ready(g); n++) { ((Interactable)g.GetComponentInChildren<Interactable>()).Interact(P, false, false); yield return Wait(0.6f); }
            if (!g || !(g.GetComponentInChildren<Fireplace>() is Fireplace f) || !f || !LowFire(g)) yield break;
            // Половины хватит надолго, остальное топливо пригодится для стройки. alt=true — подложить, а не погасить.
            for (int n = 0; n < 10 && f && f.m_nview.GetZDO().GetFloat(ZDOVars.s_fuel) < f.m_maxFuel / 2 && Count(f.m_fuelItem.name) > 0; n++) { f.Interact(P, false, true); yield return Wait(0.4f); }
        }

        // Вызывается каждый тик физики, пока модель на связи.
        void Autonomy()
        {
            if (!auto || paused || defending || Time.time - lastCommand > 300) return;
            if (stack.Count > 0 && Time.time > nextMeal)
            {
                nextMeal = Time.time + 10;
                var meal = P.InAttack() || doing == "eat" || doing == "transfer" ? null : P.GetInventory().GetAllItems()
                    .Where(i => i.m_shared.m_itemType == ItemDrop.ItemData.ItemType.Consumable && i.m_shared.m_food > 0 && P.CanEat(i, false))
                    .OrderByDescending(i => i.m_shared.m_food + i.m_shared.m_foodStamina).FirstOrDefault();
                if (meal != null) P.UseItem(P.GetInventory(), meal, true);
            }
            if (stack.Count == 0 && Time.time - actionEnd > 5 && Time.time > nextChores && !InventoryGui.IsVisible())
            {
                nextChores = Time.time + 20;
                if (!Upkeep(20).Any() && !(Hammer() != null && Damaged(20).Any())) return;
                previous = new { name = action, status, detail };
                nextChores = Time.time + 120; // недоступную деталь не пробуем без конца
                Begin("chores", Chores(20));
            }
        }
    }
}
