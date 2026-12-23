using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace ValheimBot
{
    // Разведка пути: мысленно проходим его телом персонажа и заранее узнаём, где прыгать, что обойти и где остановиться.
    // Здесь только геометрия, поэтому test_route/ проверяет этот файл без игры. Знания об объектах игры — в Ahead.cs.
    public partial class Bot
    {
        class Hurdle
        {
            public string What; // jump, enemy, door, blocked, steep, drop, water, unknown
            public Vector3 At;  // последнее свободное место перед помехой
            public Collider Obj;
            public Character Who;
            public float Dist, Height;
            public int Next;    // угол пути, к которому шли
            public string Plan;
            public bool Stops => What != "jump" && What != "enemy";
        }

        const float Stride = 0.5f, Climb = 0.35f, Girth = 0.3f, Tall = 1.75f;

        // Нижние 35 см не считаем: на такую высоту персонаж просто наступает.
        static Collider Blocker(Vector3 feet) => Physics.OverlapCapsule(feet + Vector3.up * (Climb + Girth), feet + Vector3.up * (Tall - Girth), Girth, Solid, QueryTriggerInteraction.Ignore).FirstOrDefault();

        static Collider Between(Vector3 a, Vector3 b) => Physics.CapsuleCast(a + Vector3.up * (Climb + Girth), a + Vector3.up * (Tall - Girth), Girth, (b - a).normalized, out var hit, Vector3.Distance(a, b), Solid, QueryTriggerInteraction.Ignore)
            ? hit.collider : Blocker(b);

        // Идёт по пути шагами по полметра до первой непреодолимой помехи. end — где закончил.
        static List<Hurdle> Scan(Vector3 from, List<Vector3> path, float limit, out Vector3 end)
        {
            var found = new List<Hurdle>();
            float top = JumpTop(), walked = 0, fall = 0;
            int steep = 0, hops = 0;
            Vector3 at = from, edge = from;
            Hurdle over = null; // препятствие, над которым летим; at.y тогда — высота места прыжка
            List<Hurdle> Stop(string what, Vector3 where, Collider obj, float height, int next)
            {
                found.Add(new Hurdle { What = what, At = where, Obj = obj, Dist = Mathf.Max(0, walked - Flat(at - where)), Height = height, Next = next });
                return found;
            }
            for (int i = 0; i < path.Count; i++)
                while (true)
                {
                    end = at;
                    var way = path[i] - at; way.y = 0;
                    if (way.magnitude < 0.05f) break;
                    if (walked > limit) return found;
                    var next = at + Vector3.ClampMagnitude(way, Stride);
                    if (!Physics.Raycast(next + Vector3.up * (Mathf.Max(top, Climb) + 0.1f), Vector3.down, out var floor, 60, Solid, QueryTriggerInteraction.Ignore)) return Stop("unknown", at, null, 0, i);
                    float h = floor.point.y - at.y;
                    if (over == null)
                    {
                        if (Shallow(floor.point) == false) return Stop("water", at, null, 0, i);
                        string kind = Sort(floor.collider);
                        // С уступа вниз тело сначала идёт ровно, потом падает.
                        var wall = Between(at, h < -Climb ? next : floor.point);
                        if (wall == null && kind != "fire" && (h <= Climb || kind == "ground" || kind == "ladder"))
                        {
                            steep = kind == "ground" && h > 0 && Vector3.Angle(floor.normal, Vector3.up) > 38 ? steep + 1 : 0; // круче игрок скользит вниз
                            if (steep == 1) edge = at;
                            if (steep == 3) return Stop("steep", edge, null, floor.point.y - edge.y, i);
                            if (h < -1) { if (fall == 0) edge = at; fall -= h; }
                            else if (fall > 4) return Stop("drop", edge, null, fall, i);
                            else fall = 0;
                            at = floor.point; walked += Vector3.ClampMagnitude(way, Stride).magnitude;
                            continue;
                        }
                        if (fall > 4) return Stop("drop", edge, null, fall, i);
                        var obj = wall ?? floor.collider;
                        kind = Sort(obj);
                        if (kind == "door") return Stop("door", at, obj, 0, i);
                        if (top <= Climb || found.Count >= JumpsLeft() || kind == "fire" || kind == "tree" || UnderRoof(at)) return Stop("blocked", at, obj, 0, i);
                        over = new Hurdle { What = "jump", At = at, Obj = obj, Dist = walked, Next = i, Height = Mathf.Clamp(obj.bounds.max.y - at.y, Climb, top) };
                        hops = 0;
                    }
                    var lift = Vector3.up * (top - Climb);
                    if (h > top || ++hops > 4 || Between(at + lift, next + lift) != null) return Stop("blocked", over.At, over.Obj, 0, over.Next);
                    walked += Vector3.ClampMagnitude(way, Stride).magnitude;
                    if (h > -3 && Shallow(floor.point) && Blocker(floor.point) == null) { found.Add(over); over = null; at = floor.point; }
                    else at = next;
                }
            end = at;
            return over == null ? found : Stop("blocked", over.At, over.Obj, 0, over.Next); // путь кончился внутри препятствия
        }

        // Если напрямик заметно короче, чем по навмешу, идём напрямик, даже если придётся прыгать.
        static void Cut(Vector3 from, List<Vector3> path, Vector3 goal)
        {
            // Навмеш не довёл до цели: возможно, мешает только то, что можно перепрыгнуть.
            if (Flat(path[path.Count - 1] - goal) > 2 && Flat(goal - from) < 25)
            {
                var way = Scan(from, new List<Vector3> { goal }, 30, out var end);
                var stop = way.FirstOrDefault(h => h.Stops);
                // Последнюю помеху прощаем, если это и есть цель, а не стена перед ней.
                if (stop == null ? Mathf.Abs(end.y - goal.y) < 1.5f : stop.What == "blocked" && Flat(stop.At - goal) < 2 && !Wall(stop.At, goal)) { path.Clear(); path.Add(goal); return; }
            }
            var along = new float[path.Count];
            for (int k = 0; k < path.Count; k++) along[k] = k == 0 ? Flat(path[0] - from) : along[k - 1] + Flat(path[k] - path[k - 1]);
            for (int k = path.Count - 1; k > 0; k--)
            {
                float straight = Flat(path[k] - from), save = along[k] - straight;
                if (straight > 25 || save < 2) continue;
                var way = Scan(from, new List<Vector3> { path[k] }, 30, out var end);
                if (way.Any(h => h.Stops) || Mathf.Abs(end.y - path[k].y) > 1.5f || save < 2 + 3 * way.Count) continue;
                path.RemoveRange(0, k);
                return;
            }
        }

        // Обойти помеху, которую навмеш не учёл: ближайшая точка сбоку, через которую проходят оба отрезка.
        static bool Sidestep(Vector3 from, List<Vector3> path, Hurdle h)
        {
            int k = h.Next;
            while (k < path.Count - 1 && Flat(path[k] - h.At) < 3) k++;
            var ahead = path[k] - h.At; ahead.y = 0;
            if (ahead.magnitude < 2.5f) return false; // это и есть цель
            var after = h.At + Vector3.ClampMagnitude(path[k] - h.At, 6);
            var across = Vector3.Cross(Vector3.up, ahead.normalized);
            foreach (var r in new[] { 1.5f, 3f, 5f, 8f, 12f })
                foreach (var side in new[] { r, -r })
                {
                    var via = h.At + across * side;
                    if (Scan(from, new List<Vector3> { via, after }, 40, out var end).Any(x => x.Stops) || Mathf.Abs(end.y - after.y) > 3) continue;
                    path.RemoveRange(0, k);
                    path.InsertRange(0, new[] { via, after });
                    return true;
                }
            return false;
        }

        // Расстояние по горизонтали от точки до пути. along — сколько до неё идти, side — с какой она стороны, вправо со знаком плюс.
        static float Gap(Vector3 from, List<Vector3> path, Vector3 p, out float along, out float side)
        {
            float best = float.MaxValue, walked = 0;
            along = side = 0;
            var a = from; a.y = 0; p.y = 0;
            foreach (var corner in path)
            {
                var b = corner; b.y = 0;
                float len = Vector3.Distance(a, b);
                if (len > 0.01f)
                {
                    var dir = (b - a) / len;
                    float t = Mathf.Clamp(Vector3.Dot(p - a, dir), 0, len), d = Vector3.Distance(p, a + dir * t);
                    if (d < best) { best = d; along = walked + t; side = Vector3.Dot(p - a, Vector3.Cross(Vector3.up, dir)); }
                    walked += len;
                }
                a = b;
            }
            return best;
        }

        // Через сколько секунд после прыжка ноги окажутся на высоте h.
        static float RiseTime(float h, float speed, float gravity) => (speed - Mathf.Sqrt(Mathf.Max(0, speed * speed - 2 * gravity * h))) / gravity;

        // Та же формула, что у игры: первые 4 метра бесплатны.
        static float FallDamage(float height) => Mathf.Clamp01((height - 4) / 16) * 100;
    }
}
