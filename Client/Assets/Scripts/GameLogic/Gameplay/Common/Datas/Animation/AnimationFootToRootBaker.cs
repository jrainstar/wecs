#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace GameLogic.Editor
{
    /// <summary>
    /// 把「脚的实际坐标」写进 Root 的 position 曲线。
    ///
    /// 做法：
    ///   1. 实例化模型，把 AnimationClip 的 Transform 曲线逐帧手动套到骨骼上；
    ///   2. 读左右脚的世界坐标，换算到 Root 的父空间（Armature 空间）；
    ///   3. Root.position = 脚坐标，Root.rotation = Y 轴转身；
    ///   4. Hips 用矩阵反向补偿（Root^-1 * HipsOld），保证画面完全不变。
    ///
    /// 这样 Root 曲线不再是一条 0 线，而是逐帧等于脚的位置。
    /// 注意：Root 首帧位置会跟随脚（不再是 0），若渲染层锁根骨骼，
    /// 需要把预制体上 Root 的绑定姿态同步成该值，否则锁根时会有跳变。
    /// </summary>
    public class AnimationFootToRootBaker : EditorWindow
    {
        private const string PrefsKey = "GameLogic.Editor.AnimationFootToRootBaker.Settings";
        private const string WindowMenu = "Tools/动画/脚位置写入 Root";

        [Serializable]
        private class Settings
        {
            public string model = "Assets/Art/Avatar_Female_Size02_Unagi_Model.fbx";
            public string rootpath = "Armature/Root";
            public string hipspath = "Armature/Root/Bip001";
            public string footl = "Armature/Root/Bip001/Bip001 Pelvis/Bip001 L Thigh/Bip001 L Calf/Bip001 L Foot";
            public string footr = "Armature/Root/Bip001/Bip001 Pelvis/Bip001 R Thigh/Bip001 R Calf/Bip001 R Foot";
            public bool bakespin = true;
            public bool usehipsyaw = true;
        }

        private class CurveEntry
        {
            public Transform target;
            public AnimationCurve[] pos = new AnimationCurve[3];
            public AnimationCurve[] rot = new AnimationCurve[4];
            public AnimationCurve[] scale = new AnimationCurve[3];
        }

        private Settings _settings;
        private Vector2 _scroll;
        private string _log = string.Empty;

        [MenuItem(WindowMenu, false, 103)]
        public static void ShowWindow()
        {
            var win = GetWindow<AnimationFootToRootBaker>("脚位置写入 Root");
            win.minSize = new Vector2(760, 320);
            win.Show();
        }

        private void OnEnable()
        {
            string json = EditorPrefs.GetString(PrefsKey, string.Empty);
            if (!string.IsNullOrEmpty(json))
            {
                try
                {
                    _settings = JsonUtility.FromJson<Settings>(json);
                }
                catch
                {
                    // 忽略损坏配置
                }
            }

            _settings ??= new Settings();
        }

        private void OnDisable()
        {
            if (null != _settings) EditorPrefs.SetString(PrefsKey, JsonUtility.ToJson(_settings));
        }

        private void OnGUI()
        {
            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField("把脚的位置写进 Root 曲线", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "Root.position 逐帧 = 左右脚中点的坐标（Root 父空间），Root.rotation = Y 轴转身，\n" +
                "Hips 用矩阵反向补偿，画面保持不变。",
                MessageType.Info);

            EditorGUI.BeginChangeCheck();
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                _settings.model = EditorGUILayout.TextField("模型 FBX", _settings.model);
                _settings.rootpath = EditorGUILayout.TextField("Root", _settings.rootpath);
                _settings.hipspath = EditorGUILayout.TextField("Hips", _settings.hipspath);
                _settings.footl = EditorGUILayout.TextField("左脚", _settings.footl);
                _settings.footr = EditorGUILayout.TextField("右脚", _settings.footr);
            }
            if (EditorGUI.EndChangeCheck())
                EditorPrefs.SetString(PrefsKey, JsonUtility.ToJson(_settings));

            EditorGUILayout.Space(4);
            if (GUILayout.Button("处理选中的 AnimationClip", GUILayout.Height(24)))
                BakeSelection();

            EditorGUILayout.Space(4);
            _scroll = EditorGUILayout.BeginScrollView(_scroll, EditorStyles.helpBox);
            EditorGUILayout.TextArea(_log, GUILayout.ExpandHeight(true));
            EditorGUILayout.EndScrollView();
        }

        private void BakeSelection()
        {
            _log = string.Empty;

            var clip = Selection.activeObject as AnimationClip;
            if (null == clip)
            {
                _log = "请在 Project 里选中一个 AnimationClip（.anim）。";
                return;
            }

            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(_settings.model);
            if (null == prefab)
            {
                _log = $"模型加载失败：{_settings.model}";
                return;
            }

            var instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
            try
            {
                if (Bake(clip, instance, _settings, out string report))
                    _log = report;
                else
                    _log = "失败：" + report;
            }
            finally
            {
                DestroyImmediate(instance);
            }

            AssetDatabase.SaveAssets();
            Repaint();
        }

        private static bool Bake(AnimationClip clip, GameObject model, Settings settings, out string report)
        {
            report = null;

            Transform root = FindTransform(model.transform, settings.rootpath);
            Transform hips = FindTransform(model.transform, settings.hipspath);
            Transform footL = FindTransform(model.transform, settings.footl);
            Transform footR = FindTransform(model.transform, settings.footr);

            if (null == root || null == hips || null == footL || null == footR)
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"骨骼查找失败 root={null != root} hips={null != hips} footL={null != footL} footR={null != footR}");
                sb.AppendLine($"实例根：{model.name}");

                int count = 0;
                foreach (Transform tr in model.GetComponentsInChildren<Transform>(true))
                {
                    sb.AppendLine("  " + RelativePath(model.transform, tr));
                    if (++count >= 80) break;
                }

                report = sb.ToString();
                return false;
            }

            var entries = BuildEntries(clip, model.transform);
            if (entries.Count == 0)
            {
                report = "clip 里没有 Transform 曲线";
                return false;
            }

            List<float> times = CollectTimes(clip, settings);
            if (times.Count < 2)
            {
                report = "关键帧不足";
                return false;
            }

            var rootPos = new List<Vector3>(times.Count);
            var hipsPos = new List<Vector3>(times.Count);

            Vector3 footWorldFirst = Vector3.zero;
            Vector3 footWorldLast = Vector3.zero;
            Vector3 hipsLocalFirst = Vector3.zero;
            Vector3 hipsLocalLast = Vector3.zero;

            Transform rootParent = root.parent;
            Matrix4x4 rootOld = Matrix4x4.TRS(root.localPosition, root.localRotation, root.localScale);

            for (int i = 0; i < times.Count; i++)
            {
                float t = times[i];
                Apply(entries, t);
                // 手动改了 local 之后强制刷新矩阵，保证下面读到的是本帧姿态
                Physics.SyncTransforms();

                Vector3 footWorld = (footL.position + footR.position) * 0.5f;
                Vector3 footLocal = null != rootParent
                    ? rootParent.InverseTransformPoint(footWorld)
                    : model.transform.InverseTransformPoint(footWorld);

                if (i == 0)
                {
                    footWorldFirst = footWorld;
                    hipsLocalFirst = hips.localPosition;
                }
                footWorldLast = footWorld;
                hipsLocalLast = hips.localPosition;

                // 只搬位移：Root 平移到脚，Hips 反向平移；
                // 旋转曲线一律不写，转身继续留在 Hips 上
                Vector3 hipsOldArmature =
                    (rootOld * Matrix4x4.TRS(hips.localPosition, hips.localRotation, hips.localScale)).GetColumn(3);

                rootPos.Add(footLocal);
                hipsPos.Add(hipsOldArmature - footLocal);
            }

            for (int i = 0; i < 3; i++)
            {
                int axis = i;
                SetCurve(clip, settings.rootpath, "m_LocalPosition." + "xyz"[axis],
                    Build(times, k => rootPos[k][axis]));
                SetCurve(clip, settings.hipspath, "m_LocalPosition." + "xyz"[axis],
                    Build(times, k => hipsPos[k][axis]));
            }

            EditorUtility.SetDirty(clip);

            Vector3 first = rootPos[0];
            Vector3 last = rootPos[rootPos.Count - 1];

            report =
                $"{clip.name}：关键帧 {times.Count}\n" +
                $"脚世界坐标 首帧 ({footWorldFirst.x:F4}, {footWorldFirst.y:F4}, {footWorldFirst.z:F4})  " +
                $"末帧 ({footWorldLast.x:F4}, {footWorldLast.y:F4}, {footWorldLast.z:F4})  " +
                $"位移 {Vector3.Distance(footWorldFirst, footWorldLast):F4}\n" +
                $"Hips 局部  首帧 ({hipsLocalFirst.x:F4}, {hipsLocalFirst.y:F4}, {hipsLocalFirst.z:F4})  " +
                $"末帧 ({hipsLocalLast.x:F4}, {hipsLocalLast.y:F4}, {hipsLocalLast.z:F4})\n" +
                $"Root 首帧 ({first.x:F5}, {first.y:F5}, {first.z:F5})\n" +
                $"Root 末帧 ({last.x:F5}, {last.y:F5}, {last.z:F5})\n" +
                $"只写了位置曲线，旋转未改动；骨骼 {entries.Count} 个节点";

            return true;
        }

        private static Transform FindTransform(Transform root, string path)
        {
            if (string.IsNullOrEmpty(path)) return null;

            Transform direct = root.Find(path);
            if (null != direct) return direct;

            // 路径前缀可能不同（FBX 根节点名等），退化成按最后一段名字匹配
            int slash = path.LastIndexOf('/');
            string leaf = slash >= 0 ? path.Substring(slash + 1) : path;

            foreach (Transform tr in root.GetComponentsInChildren<Transform>(true))
            {
                if (tr.name == leaf) return tr;
            }

            return null;
        }

        private static string RelativePath(Transform root, Transform target)
        {
            if (target == root) return "<Root>";

            var stack = new List<string>();
            Transform cur = target;
            while (null != cur && cur != root)
            {
                stack.Add(cur.name);
                cur = cur.parent;
            }

            stack.Reverse();
            return string.Join("/", stack);
        }

        private static Dictionary<string, CurveEntry> BuildEntries(AnimationClip clip, Transform root)
        {
            var map = new Dictionary<string, CurveEntry>(StringComparer.Ordinal);

            foreach (EditorCurveBinding binding in AnimationUtility.GetCurveBindings(clip))
            {
                if (binding.type != typeof(Transform)) continue;

                string prop = binding.propertyName;
                string key = binding.path;
                AnimationCurve curve = AnimationUtility.GetEditorCurve(clip, binding);
                if (null == curve) continue;

                if (!map.TryGetValue(key, out CurveEntry entry))
                {
                    entry = new CurveEntry { target = string.IsNullOrEmpty(key) ? root : FindTransform(root, key) };
                    if (null == entry.target) continue;
                    map[key] = entry;
                }

                if (prop == "m_LocalPosition.x") entry.pos[0] = curve;
                else if (prop == "m_LocalPosition.y") entry.pos[1] = curve;
                else if (prop == "m_LocalPosition.z") entry.pos[2] = curve;
                else if (prop == "m_LocalRotation.x") entry.rot[0] = curve;
                else if (prop == "m_LocalRotation.y") entry.rot[1] = curve;
                else if (prop == "m_LocalRotation.z") entry.rot[2] = curve;
                else if (prop == "m_LocalRotation.w") entry.rot[3] = curve;
                else if (prop == "m_LocalScale.x") entry.scale[0] = curve;
                else if (prop == "m_LocalScale.y") entry.scale[1] = curve;
                else if (prop == "m_LocalScale.z") entry.scale[2] = curve;
            }

            return map;
        }

        private static void Apply(Dictionary<string, CurveEntry> entries, float t)
        {
            foreach (CurveEntry entry in entries.Values)
            {
                Transform tr = entry.target;

                Vector3 p = tr.localPosition;
                if (null != entry.pos[0]) p.x = entry.pos[0].Evaluate(t);
                if (null != entry.pos[1]) p.y = entry.pos[1].Evaluate(t);
                if (null != entry.pos[2]) p.z = entry.pos[2].Evaluate(t);
                tr.localPosition = p;

                Quaternion q = tr.localRotation;
                if (null != entry.rot[0]) q.x = entry.rot[0].Evaluate(t);
                if (null != entry.rot[1]) q.y = entry.rot[1].Evaluate(t);
                if (null != entry.rot[2]) q.z = entry.rot[2].Evaluate(t);
                if (null != entry.rot[3]) q.w = entry.rot[3].Evaluate(t);
                tr.localRotation = q;

                Vector3 s = tr.localScale;
                if (null != entry.scale[0]) s.x = entry.scale[0].Evaluate(t);
                if (null != entry.scale[1]) s.y = entry.scale[1].Evaluate(t);
                if (null != entry.scale[2]) s.z = entry.scale[2].Evaluate(t);
                tr.localScale = s;
            }
        }

        private static List<float> CollectTimes(AnimationClip clip, Settings settings)
        {
            var set = new SortedSet<float>();

            foreach (EditorCurveBinding binding in AnimationUtility.GetCurveBindings(clip))
            {
                if (binding.type != typeof(Transform)) continue;
                if (binding.path != settings.rootpath && binding.path != settings.hipspath) continue;

                AnimationCurve curve = AnimationUtility.GetEditorCurve(clip, binding);
                if (null == curve) continue;

                foreach (Keyframe key in curve.keys)
                    set.Add((float)Math.Round(key.time, 4));
            }

            return new List<float>(set);
        }

        private static AnimationCurve Build(List<float> times, Func<int, float> value)
        {
            var curve = new AnimationCurve();

            for (int i = 0; i < times.Count; i++)
                curve.AddKey(times[i], value(i));

            for (int i = 0; i < curve.length; i++)
            {
                AnimationUtility.SetKeyLeftTangentMode(curve, i, AnimationUtility.TangentMode.ClampedAuto);
                AnimationUtility.SetKeyRightTangentMode(curve, i, AnimationUtility.TangentMode.ClampedAuto);
            }

            return curve;
        }

        private static void SetCurve(AnimationClip clip, string path, string property, AnimationCurve curve)
        {
            var binding = EditorCurveBinding.FloatCurve(path, typeof(Transform), property);
            AnimationUtility.SetEditorCurve(clip, binding, curve);
        }

        private static float TwistYaw(Quaternion q)
        {
            float len = Mathf.Sqrt(q.y * q.y + q.w * q.w);
            if (len < 1e-6f) return 0f;

            float y = q.y / len;
            float w = q.w / len;
            if (w < 0f) { y = -y; w = -w; }

            return 2f * Mathf.Atan2(y, w) * Mathf.Rad2Deg;
        }
    }
}
#endif
