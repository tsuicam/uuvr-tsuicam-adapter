// tsuicam UUVR: generic tsuicam adapter for Unity games made VR with UUVR (Universal Unity VR, BepInEx 5, Mono).
// Adds one extra camera at the tsuicam panel pose, renders it to 1920x1080 and sends it via Spout2 ("tsuicam")
// through TsuicamKit. Nothing game-specific: the camera copies the game camera UUVR drives.
//
// UUVR tracks head rotation only (no positional tracking), so the room is placed with the player's head at the
// game camera: camera = head + (panel - HMD) in the tracking frame UUVR uses, rotated by UUVR's camera offset.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using BepInEx;
using Tsuicam.Kit;
using UnityEngine;

namespace Tsuicam.UUVR
{
    [BepInPlugin("tsuicam.uuvr", "tsuicam UUVR", "1.0.0")]
    public class TsuicamUUVR : BaseUnityPlugin
    {
        const int Width = 1920, Height = 1080;
        const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        // Settings (tsuicam_uuvr.properties next to the DLL, reloaded live)
        int _port = TsuicamKit.DefaultPort; // must match the tsuicam app; read at start only
        bool _horizonLock = true;   // room follows only the game camera's yaw (no pitch/roll swinging the camera)
        bool _copyEffects = true;   // copy the game camera's image effects / post-processing onto the capture camera

        readonly float[] _pose = new float[8];
        bool _ready;
        IntPtr _renderEvent;
        RenderTexture _rt;
        // UUVR makes every game camera VR. Games often stack several (sky, world, weapon): each one gets a copy,
        // rendered into the same texture in the same order.
        class Pair { public Camera Game, Copy; public Transform Anchor; public readonly List<UnityEngine.Object> Clones = new List<UnityEngine.Object>(); }
        readonly List<Pair> _pairs = new List<Pair>();
        Type _vrCameraType;
        string _configPath;
        DateTime _configTime;
        float _nextConfigCheck, _nextSearch;
        bool _live;      // a fresh pose arrived and copies are rendering
        Vector3 _rel;    // panel position relative to the head, in the tracking frame (computed once per frame)
        Quaternion _relRot;
        int _relFrame = -1;

        void Awake()
        {
            string dir = Path.GetDirectoryName(Info.Location);
            _configPath = Path.Combine(dir, "tsuicam_uuvr.properties");
            LoadConfig();

            if (SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Direct3D11)
            {
                Logger.LogError("tsuicam: only Direct3D 11 is supported for now, this game uses " + SystemInfo.graphicsDeviceType);
                return;
            }
            string dll = Path.Combine(dir, "TsuicamKit.dll");
            if (!TsuicamKit.Load(dll)) { Logger.LogError("tsuicam: cannot load " + dll); return; }
            if (TsuicamKit.tak_init(Paths.ProcessName, _port, TsuicamKit.SpaceUnity) != 1)
            {
                Logger.LogError("tsuicam: cannot listen on UDP " + _port);
                return;
            }
            _renderEvent = TsuicamKit.tak_render_event_func();
            // Unity's D3D11 render textures arrive upside down in Spout
            TsuicamKit.tak_set("flipVertical", 1f);
            _rt = new RenderTexture(Width, Height, 24, RenderTextureFormat.ARGB32) { name = "TsuicamCamera" };
            _rt.Create();
            TsuicamKit.tak_set_frame_d3d11(_rt.GetNativeTexturePtr());
            Camera.onPreCull += OnAnyPreCull;
            _ready = true;
            Logger.LogInfo("tsuicam: ready as '" + Paths.ProcessName + "', listening on 127.0.0.1:" + _port);
            StartCoroutine(SendAtEndOfFrame());
        }

        void Update()
        {
            if (!_ready) return;
            if (Time.unscaledTime >= _nextConfigCheck)
            {
                _nextConfigCheck = Time.unscaledTime + 1f;
                if (File.Exists(_configPath) && File.GetLastWriteTime(_configPath) != _configTime)
                {
                    LoadConfig();
                    Logger.LogInfo($"tsuicam: settings reloaded (horizonLock={_horizonLock}, copyEffects={_copyEffects})");
                }
            }

            _live = TsuicamKit.tak_get_camera(_pose) == 1;
            if (_live && Time.unscaledTime >= _nextSearch)
            {
                _nextSearch = Time.unscaledTime + 1f;
                SyncCameras();
            }
            foreach (var p in _pairs)
                if (p.Copy != null) p.Copy.enabled = _live && p.Game != null && p.Game.isActiveAndEnabled;
        }

        // Placed right before each copy renders, after the game and UUVR have moved their cameras this frame.
        void OnAnyPreCull(Camera c)
        {
            Pair p = null;
            foreach (var q in _pairs) if (q.Copy == c) { p = q; break; }
            if (p == null || p.Game == null || p.Anchor == null) return;

            if (_relFrame != Time.frameCount)
            {
                _relFrame = Time.frameCount;
                // Panel and HMD in the tracking frame Unity uses for UUVR's head rotation (Unity coordinates)
                var camPos = new Vector3(_pose[0], _pose[1], _pose[2]);
                var camRot = new Quaternion(_pose[3], _pose[4], _pose[5], _pose[6]);
                Quaternion toTracking = OpenVRHead.StandingToTracking();
                _rel = toTracking * (camPos - OpenVRHead.Position());
                _relRot = toTracking * camRot;
            }

            Quaternion room = p.Anchor.rotation;
            if (_horizonLock)
            {
                var fwd = Vector3.ProjectOnPlane(room * Vector3.forward, Vector3.up);
                room = fwd.sqrMagnitude > 1e-6f ? Quaternion.LookRotation(fwd, Vector3.up) : Quaternion.identity;
            }
            c.transform.position = p.Anchor.position + room * _rel;
            c.transform.rotation = room * _relRot;
            c.fieldOfView = _pose[7];
            // Games change the camera's layers (menus, cutscenes): follow it every frame
            c.cullingMask = p.Game.cullingMask;
        }

        // Rebuilds the copies when the set of game cameras UUVR drives changes (new scene, menus).
        void SyncCameras()
        {
            if (_vrCameraType == null)
                _vrCameraType = AppDomain.CurrentDomain.GetAssemblies()
                    .Select(a => a.GetType("Uuvr.VrCamera.VrCamera", false)).FirstOrDefault(t => t != null);
            if (_vrCameraType == null) return;

            // Unity's render order: by depth, cameras that clear the screen first among equals (sky before world)
            var cams = Camera.allCameras
                .Where(c => c.targetTexture == null && c.GetComponent(_vrCameraType) != null)
                .Select((c, i) => new { c, i })
                .OrderBy(x => x.c.depth).ThenBy(x => Clears(x.c) ? 0 : 1).ThenBy(x => x.i)
                .Select(x => x.c).ToList();
            if (cams.Count == 0) return;
            if (cams.Count == _pairs.Count && cams.Select((c, i) => _pairs[i].Game == c).All(b => b)) return;

            DestroyCopies();
            var names = new List<string>();
            for (int i = 0; i < cams.Count; i++)
            {
                var g = cams[i];
                var pair = new Pair { Game = g, Anchor = g.transform.Find("VrCameraOffset") ?? g.transform };
                pair.Copy = CreateCopy(g, i, pair.Clones);
                _pairs.Add(pair);
                names.Add($"{g.name} (depth {g.depth}, clear {g.clearFlags}, mask {g.cullingMask})");
            }
            // The first copy must clear the texture, or old frames stay behind
            var first = _pairs[0].Copy;
            if (!Clears(first)) { first.clearFlags = CameraClearFlags.SolidColor; first.backgroundColor = Color.black; }
            Logger.LogInfo("tsuicam: copying cameras: " + string.Join(" -> ", names.ToArray()));
        }

        static bool Clears(Camera c) => c.clearFlags == CameraClearFlags.Skybox || c.clearFlags == CameraClearFlags.SolidColor;

        Camera CreateCopy(Camera game, int order, List<UnityEngine.Object> clones)
        {
            // Built inactive so copied components start (Awake/OnEnable) only after everything is set.
            var go = new GameObject("TsuicamCamera_" + game.name);
            go.SetActive(false);
            DontDestroyOnLoad(go);
            var cam = go.AddComponent<Camera>();
            cam.CopyFrom(game); // layers, clipping, clear flags, rendering path ...
            go.transform.SetParent(null, false);
            go.transform.localScale = Vector3.one;
            // UUVR overrides the game camera's view matrix (relative tracking): ours is placed by its transform
            cam.ResetWorldToCameraMatrix();
            cam.ResetProjectionMatrix();
            cam.ResetStereoViewMatrices();
            cam.ResetStereoProjectionMatrices();
            cam.stereoTargetEye = StereoTargetEyeMask.None; // mono, not to the headset
            cam.targetTexture = _rt;
            cam.depth = -100 + order;
            cam.enabled = false;
            if (_copyEffects) CopyEffects(game.gameObject, go, clones);
            go.SetActive(true);
            return cam;
        }

        void DestroyCopies()
        {
            foreach (var p in _pairs)
            {
                if (p.Copy != null) { p.Copy.targetTexture = null; Destroy(p.Copy.gameObject); }
                foreach (var o in p.Clones) if (o != null) Destroy(o);
            }
            _pairs.Clear();
        }

        // Copies the camera's image effects (components with OnRenderImage) and Unity post-processing stacks.
        // Only serialized fields are copied, as the editor would; the copies build their own runtime state.
        void CopyEffects(GameObject from, GameObject to, List<UnityEngine.Object> clones)
        {
            var names = new List<string>();
            foreach (var src in from.GetComponents<MonoBehaviour>())
            {
                if (src == null) continue;
                var t = src.GetType();
                string ns = t.Namespace ?? "";
                if (ns.StartsWith("Uuvr") || ns.StartsWith("Tsuicam")) continue;
                bool effect = t.GetMethod("OnRenderImage", AnyInstance) != null
                              || t.Name == "PostProcessLayer" || t.Name == "PostProcessingBehaviour";
                if (!effect) continue;
                try
                {
                    var dst = (MonoBehaviour)to.AddComponent(t);
                    for (var tt = t; tt != null && tt != typeof(MonoBehaviour); tt = tt.BaseType)
                        foreach (var f in tt.GetFields(AnyInstance | BindingFlags.DeclaredOnly))
                        {
                            if (f.IsNotSerialized || f.IsInitOnly || f.IsLiteral) continue;
                            if (!f.IsPublic && f.GetCustomAttributes(typeof(SerializeField), true).Length == 0) continue;
                            f.SetValue(dst, CopyRef(f.GetValue(src), from, to, clones));
                        }
                    dst.enabled = src.enabled;
                    names.Add(t.Name);
                }
                catch (Exception e) { Logger.LogWarning("tsuicam: cannot copy " + t.Name + ": " + e.Message); }
            }
            if (names.Count > 0) Logger.LogInfo("tsuicam: " + from.name + " effects copied: " + string.Join(", ", names.ToArray()));
        }

        // References into the source camera point at the copy instead. Objects the effect made at runtime
        // (negative instance id: LUT textures, materials) are cloned: effects destroy them in OnDisable/OnDestroy,
        // and destroying a shared one would break the game's own camera. Render textures are rebuilt by the effect.
        static object CopyRef(object v, GameObject from, GameObject to, List<UnityEngine.Object> clones)
        {
            var o = v as UnityEngine.Object;
            if (o == null) return v;
            if (o == from) return to;
            if (o == from.transform) return to.transform;
            var c = o as Component;
            if (c != null) return c.gameObject == from ? to.GetComponent(c.GetType()) ?? (object)c : c;
            if (o is GameObject || o.GetInstanceID() >= 0) return v; // assets are shared safely
            if (o is RenderTexture) return null;
            var clone = Instantiate(o);
            clones.Add(clone);
            return clone;
        }

        void LoadConfig()
        {
            if (!File.Exists(_configPath)) return;
            _configTime = File.GetLastWriteTime(_configPath);
            bool horizon = true, effects = true;
            try
            {
                foreach (var raw in File.ReadAllLines(_configPath))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;
                    int eq = line.IndexOf('=');
                    if (eq < 0) continue;
                    string k = line.Substring(0, eq).Trim(), v = line.Substring(eq + 1).Trim().ToLowerInvariant();
                    bool on = v == "true" || v == "1" || v == "on";
                    if (k == "horizonLock") horizon = on;
                    else if (k == "copyEffects") effects = on;
                    else if (k == "port") int.TryParse(v, out _port);
                }
            }
            catch (IOException) { return; } // being written: try again next second
            _horizonLock = horizon;
            if (effects != _copyEffects) DestroyCopies(); // rebuilt within a second
            _copyEffects = effects;
        }

        IEnumerator SendAtEndOfFrame()
        {
            var wait = new WaitForEndOfFrame();
            while (true)
            {
                yield return wait;
                if (_live && _pairs.Any(p => p.Copy != null && p.Copy.enabled)) GL.IssuePluginEvent(_renderEvent, 1); // send on the render thread
            }
        }

        void OnDestroy()
        {
            Camera.onPreCull -= OnAnyPreCull;
            DestroyCopies();
            if (_ready) TsuicamKit.tak_set_frame_d3d11(IntPtr.Zero);
            if (_rt != null) { _rt.Release(); Destroy(_rt); }
        }
    }

    // HMD pose straight from the OpenVR runtime the game already started (Unity reports no position: UUVR turns
    // positional tracking off). Unity coordinates (Z mirrored), like TsuicamKit's SpaceUnity.
    static class OpenVRHead
    {
        [StructLayout(LayoutKind.Sequential)]
        struct HmdMatrix34 { public float m0, m1, m2, m3, m4, m5, m6, m7, m8, m9, m10, m11; }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate void GetPosesFn(int origin, float predictedSeconds, IntPtr poses, uint count);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate HmdMatrix34 GetSeatedToStandingFn();

        [DllImport("openvr_api", CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr VR_GetGenericInterface([MarshalAs(UnmanagedType.LPStr)] string version, ref int error);

        const int TrackingUniverseStanding = 1;
        const int PoseSize = 80; // TrackedDevicePose_t
        static bool _tried;
        static GetPosesFn _getPoses;
        static GetSeatedToStandingFn _seatedToStanding;
        static IntPtr _poseBuf;
        static Vector3 _last;
        static int _frame = -1;
        static Func<int> _trackingSpace; // Unity XRDevice.GetTrackingSpaceType: 0 = Stationary (seated), 1 = RoomScale

        static void Init()
        {
            _tried = true;
            try
            {
                int err = 0;
                IntPtr table = VR_GetGenericInterface("FnTable:IVRSystem_022", ref err);
                if (table == IntPtr.Zero || err != 0) { Debug.LogWarning("tsuicam: no OpenVR IVRSystem (" + err + "), head assumed at room origin"); return; }
                _getPoses = (GetPosesFn)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table, 11 * IntPtr.Size), typeof(GetPosesFn));
                _seatedToStanding = (GetSeatedToStandingFn)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table, 12 * IntPtr.Size), typeof(GetSeatedToStandingFn));
                _poseBuf = Marshal.AllocHGlobal(PoseSize);
            }
            catch (Exception e) { Debug.LogWarning("tsuicam: OpenVR not reachable (" + e.Message + "), head assumed at room origin"); }

            var dev = Type.GetType("UnityEngine.XR.XRDevice, UnityEngine.VRModule") ?? Type.GetType("UnityEngine.XR.XRDevice, UnityEngine.XRModule");
            var m = dev?.GetMethod("GetTrackingSpaceType", BindingFlags.Static | BindingFlags.Public);
            if (m != null) _trackingSpace = () => Convert.ToInt32(m.Invoke(null, null));
        }

        public static Vector3 Position()
        {
            if (!_tried) Init();
            if (_getPoses == null || _frame == Time.frameCount) return _last;
            _frame = Time.frameCount;
            _getPoses(TrackingUniverseStanding, 0f, _poseBuf, 1);
            if (Marshal.ReadByte(_poseBuf, 76) == 0) return _last; // bPoseIsValid
            float[] m = new float[12];
            Marshal.Copy(_poseBuf, m, 0, 12);
            _last = new Vector3(m[3], m[7], -m[11]);
            return _last;
        }

        // Rotation from standing space into the space Unity's head rotation is in (seated when Stationary).
        public static Quaternion StandingToTracking()
        {
            if (!_tried) Init();
            if (_seatedToStanding == null || _trackingSpace == null || _trackingSpace() != 0) return Quaternion.identity;
            var s = _seatedToStanding();
            // OpenVR rotation -> Unity (Z mirrored), as SteamVR_Utils.RigidTransform does
            var fwd = new Vector3(-s.m2, -s.m6, s.m10);
            var up = new Vector3(s.m1, s.m5, -s.m9);
            return Quaternion.Inverse(Quaternion.LookRotation(fwd, up));
        }
    }
}
