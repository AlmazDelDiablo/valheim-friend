// Проверка plugin/Route.cs без игры: физика Unity подменена миром из прямоугольных коробок и формулы высоты земли.
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace UnityEngine
{
    public enum QueryTriggerInteraction { Ignore }
    public class Collider { public Bounds bounds; public string kind; }
    public struct RaycastHit { public Vector3 point, normal; public Collider collider; }
    public static class Physics
    {
        public static List<Collider> Boxes = new List<Collider>();
        public static Func<float, float, float> Land;
        static readonly Collider ground = new Collider { kind = "ground" };

        public static bool Raycast(Vector3 o, Vector3 d, out RaycastHit hit, float max, int mask, QueryTriggerInteraction q)
        {
            float x = o.x, z = o.z, y = Land(x, z);
            var slope = new Vector3(Land(x - 0.05f, z) - Land(x + 0.05f, z), 0.1f, Land(x, z - 0.05f) - Land(x, z + 0.05f)).normalized;
            hit = new RaycastHit { point = new Vector3(x, y, z), normal = slope, collider = ground };
            // как в Unity: коллайдер, внутри которого начался луч, не засчитывается
            foreach (var b in Boxes.Where(b => x > b.bounds.min.x && x < b.bounds.max.x && z > b.bounds.min.z && z < b.bounds.max.z && b.bounds.max.y < o.y && b.bounds.max.y > y))
                if (b.bounds.max.y > hit.point.y) hit = new RaycastHit { point = new Vector3(x, b.bounds.max.y, z), normal = Vector3.up, collider = b };
            return hit.point.y < o.y && o.y - hit.point.y < max;
        }
        public static Collider[] OverlapCapsule(Vector3 a, Vector3 b, float r, int mask, QueryTriggerInteraction q) => Boxes.Where(c =>
        {
            float dx = Mathf.Max(c.bounds.min.x - a.x, 0, a.x - c.bounds.max.x), dz = Mathf.Max(c.bounds.min.z - a.z, 0, a.z - c.bounds.max.z);
            return dx * dx + dz * dz < r * r && a.y - r < c.bounds.max.y && b.y + r > c.bounds.min.y;
        }).ToArray();
        public static bool CapsuleCast(Vector3 a, Vector3 b, float r, Vector3 dir, out RaycastHit hit, float dist, int mask, QueryTriggerInteraction q)
        {
            hit = default;
            var inside = OverlapCapsule(a, b, r, mask, q);
            for (float t = 0; t <= dist; t += 0.02f)
                if (OverlapCapsule(a + dir * t, b + dir * t, r, mask, q).Except(inside).FirstOrDefault() is Collider c) { hit.collider = c; return true; }
            return false;
        }
    }
}

namespace ValheimBot
{
    public class Character { }
    public partial class Bot
    {
        const int Solid = 0;
        static float top = 1.1f;
        static bool roof;
        static float JumpTop() => top;
        static int jumps = 9;
        static int JumpsLeft() => jumps;
        static bool UnderRoof(Vector3 v) => roof;
        static bool Shallow(Vector3 v) => v.y > -20;
        static string Sort(Collider c) => c.kind;
        static float Flat(Vector3 v) => new Vector2(v.x, v.z).magnitude;
        static bool Wall(Vector3 a, Vector3 b) => false;

        static void Box(float x, float z, float width, float height, float depth, string kind = null, float bottom = 0) =>
            Physics.Boxes.Add(new Collider { kind = kind, bounds = new Bounds(new Vector3(x, bottom + height / 2, z), new Vector3(width, height, depth)) });
        static void World(Func<float, float, float> land = null) { Physics.Boxes.Clear(); Physics.Land = land ?? ((x, z) => 0); top = 1.1f; roof = false; }
        static List<Vector3> To(params float[] xz) => Enumerable.Range(0, xz.Length / 2).Select(i => new Vector3(xz[2 * i], 0, xz[2 * i + 1])).ToList();
        static string See(List<Vector3> path = null, float limit = 25) => string.Join(" ", Scan(Vector3.zero, path ?? To(0, 15), limit, out _).Select(h => h.What));

        static int bad;
        static void Is(string what, object got, object want) { if (Equals(got, want)) return; bad++; Console.WriteLine($"FAIL {what}: got '{got}', want '{want}'"); }

        static int Main()
        {
            World(); Is("чистое поле", See(), "");
            World((x, z) => z * 0.5f); Is("подъём 27°", See(), "");
            World((x, z) => Mathf.Max(0, z - 5) * 1.5f); Is("подъём 56°", See(), "steep");
            World((x, z) => z > 6 ? -10 : 0); Is("обрыв", See(), "drop");
            Is("глубина обрыва", Mathf.Round(Scan(Vector3.zero, To(0, 15), 25, out _)[0].Height), 10f);
            World((x, z) => z > 6 ? -2 : 0); Is("невысокий уступ вниз", See(), "");
            World((x, z) => z > 6 ? -30 : 0); Is("вода", See() is "water" or "drop", true);

            World(); Box(0, 6, 10, 0.3f, 1); Is("низкий порог", See(), "");
            World(); Box(0, 6, 10, 0.8f, 0.6f); Is("бревно", See(), "jump");
            var log = Scan(Vector3.zero, To(0, 15), 25, out var end)[0];
            Is("прыжок до бревна, а не в нём", log.At.z > 4.5f && log.At.z < 5.6f, true);
            Is("дошёл до конца", Mathf.Abs(end.z - 15) < 0.1f && end.y == 0, true);
            top = 0; Is("прыгать нельзя", See(), "blocked");
            top = 1.1f; roof = true; Is("под крышей не прыгаем", See(), "blocked");
            World(); Box(0, 6, 10, 1, 0.1f); Is("тонкий забор", See(), "jump");
            World(); Box(0, 6, 10, 0.8f, 4); Is("запрыгнуть на плиту и сойти", See(), "jump");
            World(); Box(0, 6, 10, 1.6f, 0.5f); Is("высокий забор", See(), "blocked");
            World(); Box(0, 6, 10, 0.8f, 0.6f); Box(0, 6, 10, 1, 3, null, 1.9f); Is("нет места над головой", See(), "blocked");
            World(); Box(0, 6, 2, 0.2f, 2, "fire"); Is("костёр", See(), "blocked");
            World(); Box(0, 6, 0.4f, 0.8f, 0.4f, "tree"); Is("деревце", See(), "blocked");
            World(); Box(0, 6, 2, 2, 0.2f, "door"); Is("дверь", See(), "door");
            World(); Box(0, 4, 10, 0.8f, 0.6f); Box(0, 9, 10, 0.8f, 0.6f); Is("два бревна", See(), "jump jump");
            jumps = 1; Is("сил на один прыжок", See(), "jump blocked"); jumps = 9;
            Is("дальше предела не смотрим", See(null, 6), "jump");

            // Навмеш ведёт в обход бревна, прыжок короче.
            World(); Box(0, 5, 16, 0.8f, 0.6f);
            var path = To(9, 4, 9, 6, 0, 10); Cut(Vector3.zero, path, new Vector3(0, 0, 10)); Is("срезали через бревно", path.Count, 1);
            World(); Box(0, 5, 16, 3, 0.6f);
            path = To(9, 4, 9, 6, 0, 10); Cut(Vector3.zero, path, new Vector3(0, 0, 10)); Is("через стену не режем", path.Count, 3);
            World(); Box(0, 5, 1.2f, 0.8f, 0.6f);
            path = To(1.2f, 5, 0, 10); Cut(Vector3.zero, path, new Vector3(0, 0, 10)); Is("ради полуметра не прыгаем", path.Count, 2);
            World(); Box(0, 10, 1, 5, 1); // сама цель — дерево
            path = To(0, 3); Cut(Vector3.zero, path, new Vector3(0, 0, 10)); Is("идём к дереву", path[0].z, 10f);

            World(); Box(0, 6, 2, 3, 2);
            path = To(0, 15); var h = Scan(Vector3.zero, path, 25, out _)[0];
            Is("нашли обход", Sidestep(Vector3.zero, path, h), true); Is("обход свободен", See(path), "");
            World(); Box(0, 6, 60, 3, 2);
            path = To(0, 15); h = Scan(Vector3.zero, path, 25, out _)[0];
            Is("обхода нет", Sidestep(Vector3.zero, path, h), false); Is("путь не испорчен", path.Count, 1);

            Is("расстояние до пути", Gap(Vector3.zero, To(0, 10, 10, 10), new Vector3(5, 0, 7), out var along, out var side), 3f);
            Is("вдоль пути", along, 15f); Is("справа", side, 3f);
            Is("подъём", Mathf.Abs(RiseTime(1, 8, 20) - 0.155f) < 0.001f, true);
            Is("выше прыжка", RiseTime(9, 8, 20), 0.4f);
            Is("урон", FallDamage(12), 50f); Is("без урона", FallDamage(3), 0f);
            Console.WriteLine(bad == 0 ? "ok" : bad + " failed");
            return bad;
        }
    }
}
