using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using BepInEx;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace ValheimBot
{
    public class Fail : Exception { public Fail(string m) : base(m) { } }

    // Жизненный цикл, HTTP и подмена управления. Чтение мира — World.cs, действия — Actions.cs.
    [BepInPlugin("local.valheimbot", "Valheim Bot", "0.1.0")]
    public partial class Bot : BaseUnityPlugin
    {
        const int Port = 28770;
        static Bot I;
        static Player P => Player.m_localPlayer;

        class Job { public string Cmd; public JObject Args; public object Result; public readonly ManualResetEventSlim Done = new ManualResetEventSlim(); }
        readonly ConcurrentQueue<Job> jobs = new ConcurrentQueue<Job>();
        HttpListener http;
        Harmony harmony;

        readonly Stack<IEnumerator> stack = new Stack<IEnumerator>();
        string action = "none", doing = "", status = "idle", detail = "";
        float actionStart, actionEnd, lastCommand = -999;
        bool paused, defending, escaping;

        // Управление на текущий тик физики, действия заполняют его перед yield.
        Vector3 move; bool run, block, attack, jump, dodge;

        void Awake()
        {
            I = this;
            harmony = Harmony.CreateAndPatchAll(typeof(Patches));
            Application.runInBackground = true;
            http = new HttpListener();
            http.Prefixes.Add($"http://127.0.0.1:{Port}/");
            http.Start();
            new Thread(Listen) { IsBackground = true }.Start();
            Logger.LogInfo($"listening on 127.0.0.1:{Port}");
        }

        void OnDestroy() { http?.Close(); harmony?.UnpatchSelf(); }

        void Listen()
        {
            while (http.IsListening)
            {
                HttpListenerContext c;
                try { c = http.GetContext(); } catch (Exception) { return; }
                ThreadPool.QueueUserWorkItem(_ => Serve(c));
            }
        }

        void Serve(HttpListenerContext c)
        {
            object result;
            try
            {
                // Чужая веб-страница не может послать этот заголовок без preflight, на который мы не отвечаем.
                if (c.Request.HttpMethod != "POST" || c.Request.Headers["X-Valheim-Bot"] == null)
                {
                    c.Response.StatusCode = 403; c.Response.Close(); return;
                }
                string body;
                using (var r = new StreamReader(c.Request.InputStream, Encoding.UTF8)) body = r.ReadToEnd();
                var job = new Job { Cmd = c.Request.Url.AbsolutePath.Trim('/'), Args = body == "" ? new JObject() : JObject.Parse(body) };
                jobs.Enqueue(job);
                result = job.Done.Wait(10000) ? job.Result : new { ok = false, error = "game did not answer in 10 s, outcome unknown" };
            }
            catch (JsonException e) { result = new { ok = false, error = "bad json: " + e.Message }; }
            try
            {
                var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(result, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }));
                c.Response.ContentType = "application/json";
                c.Response.OutputStream.Write(bytes, 0, bytes.Length);
                c.Response.Close();
            }
            catch (Exception) { /* клиент отключился */ }
        }

        void Update()
        {
            if (Input.GetKeyDown(KeyCode.F8))
            {
                paused = !paused;
                if (paused) Finish("stopped", "player took control with F8");
                P?.Message(MessageHud.MessageType.Center, paused ? "Бот остановлен (F8 вернёт управление)" : "Бот снова может управлять");
            }
            if (stack.Count > 0 && (P == null || P.IsDead())) Finish("failed", P == null ? "left the world" : "player died, killed by " + (P.m_lastHit?.GetAttacker() is Character k && k ? Name(k.gameObject) : P.m_lastHit?.m_hitType.ToString() ?? "environment"));
            while (jobs.TryDequeue(out var j))
            {
                try
                {
                    if (j.Cmd == "screenshot") { StartCoroutine(Screenshot(j)); continue; }
                    j.Result = Handle(j.Cmd, j.Args);
                }
                catch (Fail e) { j.Result = new { ok = false, error = e.Message }; }
                catch (Exception e) { Logger.LogError(e); j.Result = new { ok = false, error = e.GetType().Name + ": " + e.Message }; }
                j.Done.Set();
            }
        }

        object Handle(string cmd, JObject a)
        {
            if (cmd == "state")
            {
                if ((bool?)a["listening"] == true) lastCommand = Time.time; // модель на связи, самооборона нужна и без действия
                return State();
            }
            if (cmd == "chat") { var unread = chat.ToArray(); chat.Clear(); return new { ok = true, chat = unread }; }
            if (cmd == "stop") { Finish("stopped", "stop command"); return new { ok = true }; }
            if (P == null) throw new Fail("not in a world yet");
            if (cmd == "nearby") return Nearby(a);
            if (cmd == "info") return Info();
            if (cmd == "ahead") return Ahead(a);
            if (cmd == "terrain") return Terrain(a);
            if (cmd == "map") return Map(a);
            if (cmd == "say") { Say(a).MoveNext(); return new { ok = true }; } // не прерывает текущее действие
            if (cmd == "auto") { auto = (bool?)a["on"] ?? throw new Fail("on=true or on=false"); return new { ok = true, auto }; }
            if (cmd == "site") return Site(a);
            if (cmd == "recipes") return Recipes(a);
            if (cmd == "pieces") return Pieces(a);

            var routine = Command(cmd, a) ?? throw new Fail("unknown command " + cmd);
            if (paused) throw new Fail("player has control, F8 in the game gives it back");
            if (P.IsDead() || P.InCutscene() || P.IsTeleporting()) throw new Fail("player is dead, teleporting or in the intro");
            Finish("stopped", "replaced by " + cmd);
            Begin(cmd, routine);
            previous = null;
            lastCommand = Time.time;
            return new { ok = true, started = cmd };
        }

        void Begin(string name, IEnumerator routine)
        {
            action = doing = name; status = "running"; detail = ""; actionStart = Time.time;
            stack.Push(routine);
        }

        void Finish(string s, string d)
        {
            if (stack.Count == 0) return;
            stack.Clear();
            defending = escaping = false; buildPos = null; ahead.Clear();
            if (InventoryGui.IsVisible()) InventoryGui.instance.Hide();
            if (P && action != "look") Look(LevelWith(P.m_eye.position + P.m_lookDir));
            status = s; detail = d; actionEnd = Time.time;
            Logger.LogInfo($"{action}: {s} {d}");
        }

        // Вызывается каждый тик физики из SetControls локального персонажа.
        void Step()
        {
            move = Vector3.zero; run = block = attack = jump = dodge = false;
            if (P.IsDead() || P.IsTeleporting()) return;
            Reflex();
            Autonomy();
            if (stack.Count == 0) return;
            try
            {
                var top = stack.Peek();
                if (top.MoveNext()) { if (top.Current is IEnumerator inner) stack.Push(inner); }
                else
                {
                    stack.Pop();
                    if (stack.Count == 0) { stack.Push(top); Finish("done", detail); }
                }
            }
            catch (Fail e) { Finish("failed", e.Message); }
            catch (Exception e) { Logger.LogError(e); Finish("failed", e.GetType().Name + ": " + e.Message); }
            SkirtFire();
        }

        // Самооборона: модель думает секундами, поэтому на напавшего рядом отвечаем сразу, затем продолжаем прежнее дело.
        void Reflex()
        {
            if (paused || defending || doing == "fight" && stack.Count > 0) return;
            if (stack.Count == 0 && Time.time - lastCommand > 300) return; // модель ушла, персонажем играет человек
            var e = Threats(8).FirstOrDefault();
            if (e == null)
            {
                if (escaping || !P.GetSEMan().HaveStatusEffect(SEMan.s_statusEffectSmoked) || !Cover.IsUnderRoof(P.GetCenterPoint())) return;
                if (stack.Count == 0) Begin("escape", Escape()); else stack.Push(Escape());
                return;
            }
            if (InventoryGui.IsVisible()) InventoryGui.instance.Hide();
            if (stack.Count == 0) Begin("defend", Defend(e)); else stack.Push(Defend(e));
        }

        IEnumerator Defend(Character e)
        {
            defending = true;
            var before = detail;
            yield return Fight(e);
            if (stack.Count > 1) detail = before; // бой был посреди другого дела, его итог важнее
            defending = false;
        }

        IEnumerator Screenshot(Job j)
        {
            bool clean = (bool?)j.Args["hud"] == false, was = Hud.instance && Hud.instance.m_userHidden;
            if (clean && Hud.instance) { Hud.instance.m_userHidden = true; yield return new WaitForSeconds(0.3f); }
            yield return new WaitForEndOfFrame();
            Texture2D full = null, small = null; RenderTexture rt = null; var prev = RenderTexture.active;
            try
            {
                full = ScreenCapture.CaptureScreenshotAsTexture();
                int w = Math.Min(clean ? 1920 : 1280, full.width), h = full.height * w / full.width;
                rt = RenderTexture.GetTemporary(w, h, 0);
                Graphics.Blit(full, rt);
                RenderTexture.active = rt;
                small = new Texture2D(w, h, TextureFormat.RGB24, false);
                small.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                small.Apply();
                var path = Path.Combine(Paths.CachePath, "bot-screen.png");
                File.WriteAllBytes(path, small.EncodeToPNG());
                j.Result = new { ok = true, path };
            }
            catch (Exception e) { j.Result = new { ok = false, error = e.Message }; }
            finally
            {
                RenderTexture.active = prev;
                if (rt) RenderTexture.ReleaseTemporary(rt);
                if (full) Destroy(full);
                if (small) Destroy(small);
                if (clean && Hud.instance) Hud.instance.m_userHidden = was;
                j.Done.Set();
            }
        }

        // VALHEIM_BOT_START=Имя:Мир[:Пресет[:Ключ…]] — войти в локальный мир локальным персонажем, создав их при первом запуске.
        // Пресет — настройка нового мира из меню игры, например Hammer. Ключи — дополнительные настройки мира, например AllPiecesUnlocked.
        IEnumerator AutoStart(FejdStartup m)
        {
            var spec = Environment.GetEnvironmentVariable("VALHEIM_BOT_START");
            if (string.IsNullOrEmpty(spec) || Game.m_hasStartedOnce) yield break;
            string who = spec.Split(':')[0], where = spec.Split(':')[1];
            yield return new WaitForSeconds(3);
            m.ShowCharacterSelection();
            if (!PlayerProfile.HaveProfile(who.ToLower()))
            {
                m.OnCharacterNew();
                m.m_csNewCharacterName.text = who;
                yield return new WaitForSeconds(1);
                m.OnNewCharacterDone(true);
            }
            else m.SetSelectedProfile(who.ToLower());
            yield return new WaitForSeconds(1);
            var profile = m.m_profiles[m.m_profileIndex];
            if (profile.GetFilename() != who.ToLower()) { Logger.LogError("autostart: character not selected"); yield break; }
            m.OnCharacterStart();
            yield return new WaitForSeconds(1);
            if (!World.HaveWorld(where))
            {
                m.m_newWorldName.text = where;
                m.m_newWorldSeed.text = World.GenerateSeed();
                m.OnNewWorldDone(true);
                yield return new WaitForSeconds(1);
                if (spec.Split(':').Length > 2)
                {
                    if (!Enum.TryParse<WorldPresets>(spec.Split(':')[2], true, out var preset)) { Logger.LogError("autostart: unknown world preset"); yield break; }
                    m.UpdateWorldList(true);
                    m.m_world = m.FindWorld(where);
                    m.OnServerOptions();
                    if (UnifiedPopup.IsVisible()) UnifiedPopup.Pop();
                    m.m_serverOptions.OnPresetButton(ServerOptionsGUI.m_presets.First(b => b.m_preset == preset));
                    m.OnServerOptionsDone();
                }
            }
            m.UpdateWorldList(true);
            m.m_world = m.FindWorld(where);
            if (m.m_world == null) { Logger.LogError("autostart: world not found"); yield break; }
            foreach (var key in spec.Split(':').Skip(3).Select(k => k.ToLower()).Where(k => !m.m_world.m_startingGlobalKeys.Contains(k)))
                m.m_world.m_startingGlobalKeys.Add(key);
            m.m_openServerToggle.isOn = false;
            m.m_publicServerToggle.isOn = false;
            m.OnWorldStart();
        }

        static class Patches
        {
            [HarmonyPatch(typeof(FejdStartup), "Start"), HarmonyPostfix]
            static void Menu(FejdStartup __instance) => I.StartCoroutine(I.AutoStart(__instance));

            [HarmonyPatch(typeof(Player), nameof(Player.SetControls)), HarmonyPrefix]
            static void Controls(Player __instance, ref Vector3 movedir, ref bool attack, ref bool attackHold, ref bool secondaryAttack,
                ref bool secondaryAttackHold, ref bool block, ref bool blockHold, ref bool jump, ref bool crouch, ref bool run, ref bool autoRun, ref bool dodge)
            {
                if (__instance != P) return;
                I.Step();
                if (I.stack.Count == 0) return; // без действия управляет человек
                movedir = I.DeepWaterAhead() ? Vector3.zero : I.move;
                attack = attackHold = I.attack;
                secondaryAttack = secondaryAttackHold = crouch = autoRun = false;
                __instance.m_autoRun = false;
                block = __instance.m_toggleBlock ? __instance.m_blocking != I.block : I.block;
                blockHold = I.block; jump = I.jump; run = I.run; dodge = I.dodge;
            }

            [HarmonyPatch(typeof(Player), nameof(Player.Message)), HarmonyPostfix]
            static void Message(Player __instance, string msg) { if (__instance == P) I.Remember(msg); }

            [HarmonyPatch(typeof(Player), nameof(Player.GetHoveringPiece)), HarmonyPostfix]
            static void Aim(Player __instance, ref Piece __result) { if (I.repairing && __instance == P) __result = I.repairing; }

            // Набрано на этом компьютере. Перехватываем сам ввод: по сети такое сообщение не подделать.
            [HarmonyPatch(typeof(Chat), "InputText"), HarmonyPrefix]
            static void Typed(Chat __instance)
            {
                var text = __instance.m_input.text;
                if (text.StartsWith("/s ") || text.StartsWith("/w ")) text = text.Substring(3);
                if (text != "" && text[0] != '/') I.Hear("local", "local", text);
            }

            // Сюда сообщение приходит уже после проверки чёрного списка. Имя и ID внутри него пишет клиент отправителя, поэтому им не верим.
            [HarmonyPatch(typeof(Chat), "AddInworldText"), HarmonyPostfix]
            static void Heard(long senderID, Talker.Type type, string text)
            {
                if (type == Talker.Type.Ping || senderID == ZNet.instance.LocalPlayerCharacterID.UserID) return;
                var who = ZNet.instance.GetPlayerList().FirstOrDefault(p => p.m_characterID.UserID == senderID);
                I.Hear(who.m_name ?? "unknown", who.m_name == null ? "unknown" : who.m_userInfo.m_id.ToString(), text);
            }

            // Стройка: вместо луча из камеры — точка, которую назвала модель. Остальные проверки места делает игра.
            [HarmonyPatch(typeof(Player), "PieceRayTest"), HarmonyPrefix]
            static bool Ray(Player __instance, ref bool __result, out Vector3 point, out Vector3 normal, out Piece piece, out Heightmap heightmap, out Collider waterSurface)
            {
                point = normal = Vector3.zero; piece = null; heightmap = null; waterSurface = null;
                if (I.buildPos == null || __instance != P) return true;
                __result = I.BuildRay(out point, out normal, out piece, out heightmap);
                return false;
            }

            [HarmonyPatch(typeof(Player), "UpdatePlacementGhost"), HarmonyPostfix]
            static void Ghost(Player __instance) { if (I.buildPos != null && __instance == P) I.AdjustGhost(); }

            [HarmonyPatch(typeof(Player), nameof(Player.PlacePiece)), HarmonyPostfix]
            static void Placed(Vector3 pos) => I.placedAt = pos;
        }
    }
}
