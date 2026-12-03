using BepInEx;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Jatify.MapTeleport
{
    // GM-style "Teleport here": right-click an empty spot on the large map and a small card offers to take you there.
    // Right-clicking a pin still removes it, as in vanilla. For the host or a server admin (adminlist.txt), and for
    // everyone while an admin has switched "Everyone can teleport" on (#1); otherwise the map behaves as before. Works on
    // its own: with Jatify UI the card has Jatify's look, without it Valheim's (JatifyLook).
    [BepInPlugin(Guid, "MapTeleport", "1.3.0")]
    [BepInDependency("jatify.ui", BepInDependency.DependencyFlags.SoftDependency)]
    public class Plugin : BaseUnityPlugin
    {
        public const string Guid = "jatify.mapteleport";

        private void Awake()
        {
            Log.Bind(Logger);
            _harmony = new Harmony(Guid); _harmony.PatchAll(typeof(Plugin).Assembly);
        }
        private Harmony _harmony;

        private void Update() { Menu.Tick(); Instant.Tick(); }
        private void OnDestroy() { Menu.Destroy(); _harmony?.UnpatchSelf(); }   // a reload (ScriptEngine) must not leave the old copy's map hook behind

        // "Everyone can teleport": a world global key, so Valheim saves it with the world and sends it to every player;
        // nothing is needed on the server. ponytail: honour system, like the rest of this client-side mod.
        internal const string EveryoneKey = "jatify_mapteleport_everyone";
        internal static bool Everyone => ZoneSystem.instance != null && ZoneSystem.instance.GetGlobalKey(EveryoneKey);
        internal static void SetEveryone(bool on) { if (on) ZoneSystem.instance?.SetGlobalKey(EveryoneKey); else ZoneSystem.instance?.RemoveGlobalKey(EveryoneKey); }
        internal static bool CanTeleport => CanAdmin || Everyone;
        // Valheim's world is a disc of 10,000 m; past about 10,400 m the edge takes you
        internal static bool InWorld(Vector3 p) => p.x * p.x + p.z * p.z <= 10000f * 10000f;

        internal static bool CanAdmin
        {
            get
            {
                if (ZNet.instance == null) return false;
                if (ZNet.instance.LocalPlayerIsAdminOrHost()) return true;
                var me = UserInfo.GetLocalUser().UserId;
                var list = ZNet.instance.GetAdminList();
                return list != null && (list.Contains(me.ToString()) || list.Contains(me.m_userID.ToString())) || JotunnAdmin;
            }
        }

        // With Jotunn on the host, Valheim's admin list reaches a joining client before the client listens for it (Jotunn
        // holds the handshake back, not the list), so an admin's list stays empty. Jotunn tells its own clients who is an
        // admin: ask it when it is installed. No reference to Jotunn: looked up by name, once.
        private static System.Func<bool> _jotunn; private static bool _jotunnAsked;
        private static bool JotunnAdmin
        {
            get
            {
                if (!_jotunnAsked)
                {
                    _jotunnAsked = true;
                    try
                    {
                        var t = System.Type.GetType("Jotunn.Managers.SynchronizationManager, Jotunn");
                        var inst = t?.GetProperty("Instance")?.GetValue(null); var prop = t?.GetProperty("PlayerIsAdmin");
                        if (inst != null && prop != null) _jotunn = () => (bool)prop.GetValue(inst);
                    }
                    catch (System.Exception e) { Log.Info("Jotunn's admin status is not readable: " + e.Message); }
                }
                return _jotunn != null && _jotunn();
            }
        }
    }

    // Vanilla's right-click handler on the large map: on empty map (no pin under the cursor) open our card.
    [HarmonyPatch(typeof(Minimap), "RemovePinUnderPointer")]
    internal static class RightClick
    {
        private static void Prefix(Minimap __instance)
        {
            var t = Traverse.Create(__instance);
            if (t.Method("GetClosestPinToCursor").GetValue<Minimap.PinData>() != null) return;   // vanilla removes it
            if (!Plugin.CanTeleport || Player.m_localPlayer == null) return;
            var world = t.Method("ScreenToWorldPoint", new[] { typeof(Vector3) }).GetValue<Vector3>((Vector3)ZInput.pointerPosition);
            // the map square's corners lie beyond the world's edge, where Valheim kills whoever arrives: no card there
            if (!Plugin.InWorld(world)) return;
            Menu.Open(__instance, world);
        }
    }

    // Instant teleport (user: no portal loading screen): you're moved at once and held in the air, unmoving, while the
    // area loads around you, then set on its ground (a building or rock there too) with no fall damage. Valheim's own
    // teleport blacks the screen for at least 2 s; this shows the world loading in instead.
    internal static class Instant
    {
        private static Player _p; private static Vector3 _at; private static float _until;
        private static readonly AccessTools.FieldRef<Character, float> MaxAir = AccessTools.FieldRefAccess<Character, float>("m_maxAirAltitude");

        internal static void Go(Player p, Vector3 dest)
        {
            if (p.IsTeleporting()) return;
            _p = p; _at = dest; _until = Time.time + 30f;   // ponytail: 30 s cap; an area that never loads leaves you where you were put
            Hold();
        }

        private static void Hold()
        {
            _p.transform.position = _at;
            var body = _p.GetComponent<Rigidbody>(); if (body != null) { body.position = _at; body.velocity = Vector3.zero; }
            MaxAir(_p) = _at.y;   // fall damage counts from here
        }

        internal static void Tick()
        {
            if (_p == null) return;
            if (_p != Player.m_localPlayer || _p.IsDead()) { _p = null; return; }
            if (ZNetScene.instance == null || !ZNetScene.instance.IsAreaReady(_at))
            {
                if (Time.time < _until) { Hold(); return; }
                Log.Warn("teleport: the area didn't load in 30 s; left you at the spot"); _p = null; return;
            }
            // loaded: onto the solid ground there (terrain, a floor, a rock), never under it
            if (ZoneSystem.instance != null && ZoneSystem.instance.GetSolidHeight(_at, out float h)) _at.y = Mathf.Max(h, ZoneSystem.instance.m_waterLevel) + 0.5f;
            Hold(); _p = null;
        }
    }

    internal static class Menu
    {
        private const float W = 260f, Row = 48f, SwitchRow = 40f;
        private static float H = Row;
        private static RectTransform _root;
        private static Vector3 _target;
        private static Minimap _map;

        internal static bool IsOpen => _root != null && _root.gameObject.activeSelf;

        internal static void Open(Minimap map, Vector3 world)
        {
            Destroy(); _map = map; _target = world;
            Build(map, world);   // built each time: the look follows Jatify being there (or reloaded) without bookkeeping
            // next to the cursor, kept on screen
            var parent = (RectTransform)_root.parent;
            var canvas = parent.GetComponentInParent<Canvas>(); var cam = canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay ? canvas.worldCamera : null;
            RectTransformUtility.ScreenPointToLocalPointInRectangle(parent, ZInput.pointerPosition, cam, out var local);
            var r = parent.rect;
            local.x = Mathf.Clamp(local.x + 8f, r.xMin + 4f, r.xMax - W - 4f);
            local.y = Mathf.Clamp(local.y - 8f, r.yMin + H + 4f, r.yMax - 4f);
            _root.anchoredPosition = local;
        }

        internal static void Close() { if (_root != null) _root.gameObject.SetActive(false); }
        internal static void Destroy() { if (_root != null) Object.Destroy(_root.gameObject); _root = null; }

        // design (world map): a glass card, the spot in mono on the left, a "Teleport here" button on the right
        private static void Build(Minimap map, Vector3 world)
        {
            bool jatify = JatifyLook.On, admin = Plugin.CanAdmin;
            H = admin ? Row + SwitchRow : Row;
            var vanillaFont = map.m_biomeNameLarge != null ? map.m_biomeNameLarge.font : TMP_Settings.defaultFontAsset;
            Color glass = JatifyLook.Color("glass", new Color(0.09f, 0.09f, 0.1f, 0.94f)), line = JatifyLook.Color("glassLine", new Color(1f, 1f, 1f, 0.15f));
            Color button = JatifyLook.Color("raised2", new Color(0.2f, 0.2f, 0.22f, 1f)), dim = JatifyLook.Color("dim", new Color(0.75f, 0.75f, 0.78f));

            var go = new GameObject("MapTeleportCard", typeof(RectTransform)); _root = (RectTransform)go.transform;
            _root.SetParent(map.m_largeRoot.transform, false);
            _root.anchorMin = _root.anchorMax = new Vector2(0.5f, 0.5f); _root.pivot = new Vector2(0f, 1f); _root.sizeDelta = new Vector2(W, H);
            var cv = go.AddComponent<Canvas>(); cv.overrideSorting = true; cv.sortingOrder = 32500;   // above map overlays (Jatify's are near 32000)
            go.AddComponent<GraphicRaycaster>();
            Box(_root, glass, line, 10, jatify);

            var xy = Text(_root, $"x {world.x:0} · z {world.z:0}", JatifyLook.Font("mono", vanillaFont), 12f, dim);
            Place(xy.rectTransform, 12f, 0f, 120f, Row); xy.alignment = TextAlignmentOptions.MidlineLeft;

            // the button: Valheim's portal picture and the label, its width from the label
            var label = Text(null, "Teleport here", JatifyLook.Font("medium", vanillaFont), 12.5f, Color.white);
            float bw = 8f + 18f + 6f + label.GetPreferredValues().x + 12f;
            var b = new GameObject("Teleport", typeof(RectTransform)); var br = (RectTransform)b.transform; br.SetParent(_root, false);
            Place(br, W - 8f - bw, 8f, bw, 32f);
            var face = Box(br, button, line, 8, jatify);
            var btn = b.AddComponent<Button>(); btn.targetGraphic = face;
            var cb = btn.colors; cb.highlightedColor = new Color(1.25f, 1.25f, 1.25f); cb.pressedColor = new Color(0.85f, 0.85f, 0.85f); cb.selectedColor = Color.white; btn.colors = cb;
            btn.onClick.AddListener(Teleport);
            var portal = ZNetScene.instance != null ? ZNetScene.instance.GetPrefab("portal_wood")?.GetComponent<Piece>()?.m_icon : null;
            if (portal != null) { var ic = Img(br, portal, Color.white); ic.preserveAspect = true; Place(ic.rectTransform, 8f, 7f, 18f, 18f); }
            label.transform.SetParent(br, false); Place(label.rectTransform, 32f, 0f, bw - 32f, 32f); label.alignment = TextAlignmentOptions.MidlineLeft;
            if (admin) Switch(map, vanillaFont, line, dim, jatify);
        }

        // admins only: "Everyone can teleport", a line under the spot; the whole line is the button
        private static void Switch(Minimap map, TMP_FontAsset vanillaFont, Color line, Color dim, bool jatify)
        {
            bool on = Plugin.Everyone;
            var sep = Img(_root, null, line); Place(sep.rectTransform, 8f, Row, W - 16f, 1f);
            var b = new GameObject("Everyone", typeof(RectTransform)); var br = (RectTransform)b.transform; br.SetParent(_root, false);
            Place(br, 8f, Row + 4f, W - 16f, SwitchRow - 10f);
            var face = Box(br, new Color(1f, 1f, 1f, 0f), new Color(1f, 1f, 1f, 0f), 6, jatify);
            var btn = b.AddComponent<Button>(); btn.targetGraphic = face;
            var cb = btn.colors; cb.highlightedColor = new Color(1f, 1f, 1f, 0.08f); cb.normalColor = cb.selectedColor = new Color(1f, 1f, 1f, 0f); cb.pressedColor = new Color(1f, 1f, 1f, 0.14f); btn.colors = cb;
            btn.onClick.AddListener(() => { Plugin.SetEveryone(!on); Log.Info($"everyone can teleport: {!on}"); Close(); });
            var t = Text(br, "Everyone can teleport", JatifyLook.Font("medium", vanillaFont), 12f, dim);
            Place(t.rectTransform, 4f, 0f, W - 80f, SwitchRow - 10f); t.alignment = TextAlignmentOptions.MidlineLeft;
            var v = Text(br, on ? "On" : "Off", JatifyLook.Font("medium", vanillaFont), 12f, on ? JatifyLook.Color("accent", new Color(1f, 0.6f, 0.2f)) : dim);
            Place(v.rectTransform, W - 16f - 52f, 0f, 48f, SwitchRow - 10f); v.alignment = TextAlignmentOptions.MidlineRight;
        }

        // a rounded fill and its outline with Jatify, a plain fill without
        private static Image Box(RectTransform parent, Color fill, Color line, int radius, bool jatify)
        {
            var ring = jatify ? JatifyLook.Ring(radius) : null;
            if (ring != null) { var o = Img(parent, ring, line); o.type = Image.Type.Sliced; o.rectTransform.anchorMin = Vector2.zero; o.rectTransform.anchorMax = Vector2.one; o.rectTransform.offsetMin = o.rectTransform.offsetMax = Vector2.zero; }
            var f = Img(parent, jatify ? JatifyLook.Rounded(radius) : null, fill); f.type = Image.Type.Sliced; f.raycastTarget = true;
            f.rectTransform.anchorMin = Vector2.zero; f.rectTransform.anchorMax = Vector2.one; f.rectTransform.offsetMin = f.rectTransform.offsetMax = Vector2.zero;
            if (ring != null) f.transform.SetAsFirstSibling();
            return f;
        }

        private static Image Img(Transform parent, Sprite s, Color c)
        {
            var go = new GameObject("Image", typeof(RectTransform)); go.transform.SetParent(parent, false);
            var i = go.AddComponent<Image>(); i.sprite = s; i.color = c; i.raycastTarget = false; return i;
        }

        private static TextMeshProUGUI Text(Transform parent, string s, TMP_FontAsset font, float size, Color c)
        {
            var go = new GameObject("Text", typeof(RectTransform)); if (parent != null) go.transform.SetParent(parent, false);
            var t = go.AddComponent<TextMeshProUGUI>(); t.font = font; t.fontSize = size; t.color = c; t.text = s; t.raycastTarget = false;
            t.textWrappingMode = TextWrappingModes.NoWrap; t.overflowMode = TextOverflowModes.Overflow; return t;
        }

        // top-left placement inside the parent, in pixels
        private static void Place(RectTransform r, float x, float y, float w, float h)
        {
            r.anchorMin = r.anchorMax = r.pivot = new Vector2(0f, 1f); r.anchoredPosition = new Vector2(x, -y); r.sizeDelta = new Vector2(w, h);
        }

        private static void Teleport()
        {
            Close();
            var p = Player.m_localPlayer;
            if (p == null || !Plugin.CanTeleport) return;
            // Start a little above the generated ground (or the water); Instant holds you there until the area has loaded.
            float ground = WorldGenerator.instance != null ? WorldGenerator.instance.GetHeight(_target.x, _target.z) : _target.y;
            var dest = new Vector3(_target.x, Mathf.Max(ground, ZoneSystem.instance != null ? ZoneSystem.instance.m_waterLevel : 30f) + 2f, _target.z);
            Log.Info($"teleport to x={dest.x:0} z={dest.z:0}");
            Minimap.instance?.SetMapMode(Minimap.MapMode.Small);
            Instant.Go(p, dest);
        }

        // Closes on Esc, on the map closing, or on a click anywhere outside the card.
        internal static void Tick()
        {
            if (!IsOpen) return;
            if (_map == null || Minimap.instance == null || !Minimap.IsOpen() || Input.GetKeyDown(KeyCode.Escape)) { Close(); return; }
            if (Input.GetMouseButtonDown(0) || Input.GetMouseButtonDown(1))
            {
                var canvas = _root.GetComponentInParent<Canvas>();
                var cam = canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay ? canvas.worldCamera : null;
                if (!RectTransformUtility.RectangleContainsScreenPoint(_root, ZInput.pointerPosition, cam)) Close();
            }
        }
    }
}
