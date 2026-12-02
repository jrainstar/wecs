using System.Collections.Generic;
using GameLogic.Gameplay.Common;
using GameLogic.Gameplay.Logic;
using UnityEngine;
// Logic 命名空间下也有一个用于检测的 Transform, 这里统一指向 Unity 的组件
using Transform = UnityEngine.Transform;

namespace GameLogic.Gameplay.View
{
    /// <summary>
    /// 碰撞盒可视化。池化图元, 每个逻辑帧只刷新一次, 运行期不产生 GC。
    /// 只负责显示: 图元自带的 Collider 在创建时即禁用并销毁, 不参与物理模拟。
    /// 独立组件, 不侵入 ColliderInfo / Detection / Movement 等既有结构。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class ColliderDrawer : MonoBehaviour
    {
        /// <summary>是否显示</summary>
        public bool showing = true;
        /// <summary>是否只在逻辑帧推进时刷新, 关闭后每渲染帧刷新</summary>
        public bool followTick = true;

        [Header("Colors")]
        public Color boxColor = new Color(0.15f, 0.9f, 1f, 0.35f);
        public Color sphereColor = new Color(1f, 0.85f, 0.2f, 0.35f);
        public Color capsuleColor = new Color(0.4f, 1f, 0.5f, 0.35f);
        public Color cylinderColor = new Color(1f, 0.5f, 0.2f, 0.35f);
        public Color sectorColor = new Color(1f, 0.3f, 0.6f, 0.35f);

        /// <summary>跟随速度, 与 NodeAgent 一致; 越大越贴近逻辑帧, 越小越平滑但延迟越大</summary>
        private const float FOLLOW_SPEED = 12f;
        /// <summary>贴合阈值(米), 小于该值直接对齐, 避免无限逼近抖动</summary>
        private const float SNAP = 0.001f;

        /// <summary>1..5 对应 COLLISION_DEFINE.COLLIDER_*, 0 位不使用</summary>
        private const int SHAPE_COUNT = 6;
        private const int SHAPE_BOX = COLLISION_DEFINE.COLLIDER_BOX;
        private const int SHAPE_SPHERE = COLLISION_DEFINE.COLLIDER_SPHERE;
        private const int SHAPE_CAPSULE = COLLISION_DEFINE.COLLIDER_CAPSULE;
        private const int SHAPE_CYLINDER = COLLISION_DEFINE.COLLIDER_CYLINDER;
        private const int SHAPE_SECTOR = COLLISION_DEFINE.COLLIDER_SECTOR;

        private Stage m_Stage;
        private Transform m_Root;
        private uint m_Frame = uint.MaxValue;

        private readonly List<Visual>[] m_Pools = new List<Visual>[SHAPE_COUNT];
        /// <summary>本逻辑帧的分配游标, 从前往后找本帧还未被占用的实例</summary>
        private readonly int[] m_Cursor = new int[SHAPE_COUNT];
        /// <summary>ActorID -> 实例, 用于让同一个碰撞盒固定使用同一个实例</summary>
        private readonly Dictionary<ulong, Visual>[] m_Owners = new Dictionary<ulong, Visual>[SHAPE_COUNT];
        private readonly Material[] m_Materials = new Material[SHAPE_COUNT];
        /// <summary>扇形柱网格缓存, key 为整数张角 (度); 张角只来自配置, 不同值的数量很少</summary>
        private readonly Dictionary<int, Mesh> m_SectorMeshes = new Dictionary<int, Mesh>();

        /// <summary>单个可视化实例, 胶囊需要三个图元, 其余只用到 body</summary>
        private sealed class Visual
        {
            public GameObject gameObject;
            public Transform body;
            public Transform top;
            public Transform bottom;
            /// <summary>本逻辑帧的目标位置 (含 offset)</summary>
            public Vector3 targetPosition;
            /// <summary>本逻辑帧的目标旋转</summary>
            public Quaternion targetRotation;
            /// <summary>是否已完成首次定位, 未经定位的实例直接贴合, 避免从上一个位置飞过来</summary>
            public bool snapped;
            /// <summary>当前占用该实例的 ActorID, 0 表示空闲; 换主时直接瞬移</summary>
            public ulong owner;
            /// <summary>本逻辑帧是否被占用</summary>
            public bool used;
        }

        /// <summary>
        /// 绑定逻辑场景, 之后每个逻辑帧同步一次
        /// </summary>
        /// <param name="stage">逻辑场景</param>
        public void Bind(Stage stage)
        {
            m_Stage = stage;
            m_Frame = uint.MaxValue;
            if (null == m_Root)
            {
                var root = new GameObject("ColliderDrawer");
                root.hideFlags = HideFlags.DontSave;
                root.transform.SetParent(transform, false);
                m_Root = root.transform;
            }
        }

        /// <summary>
        /// 解绑, 隐藏所有图元
        /// </summary>
        public void Unbind()
        {
            m_Stage = null;
            m_Frame = uint.MaxValue;
            HideAll();
        }

        /// <summary>
        /// 闪现: 所有图元下一帧直接贴合目标位置, 不做插值。
        /// 快照恢复等位置整体瞬移的场合调用, 否则图元会从瞬移前的位置滑过去。
        /// </summary>
        public void Flash()
        {
            m_Frame = uint.MaxValue;

            for (int shape = 1; shape < SHAPE_COUNT; shape++)
            {
                List<Visual> pool = m_Pools[shape];
                if (null == pool) continue;
                for (int i = 0; i < pool.Count; i++) pool[i].snapped = false;
            }
        }

        /// <summary>
        /// 创建并绑定
        /// </summary>
        /// <param name="stage">逻辑场景</param>
        /// <param name="parent">挂载父节点</param>
        /// <returns>绘制器</returns>
        public static ColliderDrawer Attach(Stage stage, Transform parent = null)
        {
            var go = new GameObject("ColliderDrawer");
            if (null != parent) go.transform.SetParent(parent, false);
            var drawer = go.AddComponent<ColliderDrawer>();
            drawer.Bind(stage);
            return drawer;
        }

        private void LateUpdate()
        {
            if (false == showing || null == m_Stage) return;

            // 逻辑帧只负责采样目标值; 逻辑帧 25Hz, 直接贴合会一卡一卡
            if (false == followTick || m_Frame != m_Stage.frame)
            {
                m_Frame = m_Stage.frame;
                Rebuild();
            }

            // 每渲染帧阻尼插值, 与 NodeAgent 用同一套规则, 保证显示跟模型同步
            Smooth(Time.deltaTime);
        }

        /// <summary>
        /// 渲染帧插值。逻辑帧与渲染帧不对等, 这里把 25fps 的位移摊平到每个渲染帧,
        /// 规则与 NodeAgent 一致 (指数阻尼 + 贴合阈值)。
        /// </summary>
        /// <param name="tick">渲染帧时长</param>
        private void Smooth(float tick)
        {
            float t = tick > 0f ? 1f - Mathf.Exp(-FOLLOW_SPEED * tick) : 1f;

            for (int shape = 1; shape < SHAPE_COUNT; shape++)
            {
                List<Visual> pool = m_Pools[shape];
                if (null == pool) continue;

                for (int i = 0; i < pool.Count; i++)
                {
                    Visual visual = pool[i];
                    if (false == visual.used) continue;

                    Transform visualTransform = visual.gameObject.transform;

                    if (false == visual.snapped)
                    {
                        // 刚出现或刚复用, 直接贴合
                        visual.snapped = true;
                        visualTransform.SetPositionAndRotation(visual.targetPosition, visual.targetRotation);
                        continue;
                    }

                    Vector3 position = Vector3.Lerp(visualTransform.position, visual.targetPosition, t);
                    Quaternion rotation = Quaternion.Slerp(visualTransform.rotation, visual.targetRotation, t);

                    if ((position - visual.targetPosition).sqrMagnitude < SNAP * SNAP)
                    {
                        position = visual.targetPosition;
                        rotation = visual.targetRotation;
                    }

                    visualTransform.SetPositionAndRotation(position, rotation);
                }
            }
        }

        /// <summary>
        /// 从逻辑层取一次数据并刷新所有图元
        /// </summary>
        private void Rebuild()
        {
            // 重置本帧占用标记与分配游标
            for (int i = 0; i < SHAPE_COUNT; i++)
            {
                m_Cursor[i] = 0;
                List<Visual> pool = m_Pools[i];
                if (null == pool) continue;
                for (int j = 0; j < pool.Count; j++) pool[j].used = false;
            }

            if (false == m_Stage.SeekBehaviorInfos(out List<ColliderInfo> colliders))
            {
                HideUnused();
                return;
            }

            for (int i = 0; i < colliders.Count; i++)
            {
                ColliderInfo collider = colliders[i];
                if (null == collider) continue;

                int shape = collider.shape;
                if (shape <= 0 || shape >= SHAPE_COUNT) continue;

                if (false == m_Stage.SeekBehaviorInfo(collider.actor, out SpatialInfo spatial)) continue;

                Visual visual = Rent(shape, collider.actor);
                Apply(visual, collider, spatial);
            }

            HideUnused();
        }

        /// <summary>
        /// 按形状应用位置与尺寸
        /// </summary>
        private void Apply(Visual visual, ColliderInfo collider, SpatialInfo spatial)
        {
            Vector3 position = ToVector3(spatial.position);
            Quaternion rotation = ToQuaternion(spatial.euler);
            float scale = spatial.scale.AsFloat();

            switch (collider.shape)
            {
                case SHAPE_BOX:
                {
                    BoxShape box = collider.box;
                    Vector3 size = ToVector3(box.size) * scale;
                    Vector3 offset = ToVector3(box.offset) * scale;
                    visual.targetPosition = position + rotation * offset;
                    visual.targetRotation = rotation;
                    visual.gameObject.transform.localScale = new Vector3(
                        Mathf.Abs(size.x), Mathf.Abs(size.y), Mathf.Abs(size.z));
                    break;
                }
                case SHAPE_SPHERE:
                {
                    SphereShape sphere = collider.sphere;
                    float diameter = 2f * Mathf.Max(0f, sphere.radius.AsFloat() * scale);
                    Vector3 offset = ToVector3(sphere.offset) * scale;
                    visual.targetPosition = position + rotation * offset;
                    visual.targetRotation = rotation;
                    visual.gameObject.transform.localScale = Vector3.one * diameter;
                    break;
                }
                case SHAPE_CAPSULE:
                {
                    CapsuleShape capsule = collider.capsule;
                    float radius = Mathf.Max(0f, capsule.radius.AsFloat() * scale);
                    float height = Mathf.Max(0f, capsule.height.AsFloat() * scale);
                    // 圆柱段半长, 两端用等比球体补齐, 避免拉成椭球
                    float halfLength = Mathf.Max(0f, 0.5f * height - radius);
                    float diameter = 2f * radius;
                    Vector3 offset = ToVector3(capsule.offset) * scale;

                    visual.targetPosition = position + rotation * offset;
                    visual.targetRotation = rotation;

                    bool hasBody = halfLength > 0f;
                    if (visual.body.gameObject.activeSelf != hasBody) visual.body.gameObject.SetActive(hasBody);
                    visual.body.localScale = new Vector3(diameter, halfLength, diameter);

                    visual.top.localPosition = new Vector3(0f, halfLength, 0f);
                    visual.top.localScale = Vector3.one * diameter;
                    visual.bottom.localPosition = new Vector3(0f, -halfLength, 0f);
                    visual.bottom.localScale = Vector3.one * diameter;
                    break;
                }
                case SHAPE_CYLINDER:
                {
                    CylinderShape cylinder = collider.cylinder;
                    float radius = Mathf.Max(0f, cylinder.radius.AsFloat() * scale);
                    float height = Mathf.Max(0f, cylinder.height.AsFloat() * scale);
                    Vector3 offset = ToVector3(cylinder.offset) * scale;
                    // Unity Cylinder 原型高 2 直径 1
                    visual.targetPosition = position + rotation * offset;
                    visual.targetRotation = rotation;
                    visual.gameObject.transform.localScale = new Vector3(2f * radius, 0.5f * height, 2f * radius);
                    break;
                }
                case SHAPE_SECTOR:
                {
                    SectorShape sector = collider.sector;
                    float radius = Mathf.Max(0f, sector.radius.AsFloat() * scale);
                    float height = Mathf.Max(0f, sector.height.AsFloat() * scale);
                    Vector3 offset = ToVector3(sector.offset) * scale;
                    // 网格是单位扇形柱 (半径 1, 高度 1, Y 居中), 尺寸全部由 localScale 表达
                    visual.targetPosition = position + rotation * offset;
                    visual.targetRotation = rotation;
                    visual.gameObject.transform.localScale = new Vector3(radius, height, radius);

                    MeshFilter filter = visual.gameObject.GetComponent<MeshFilter>();
                    Mesh mesh = SectorMesh(sector.angle.AsFloat());
                    if (null != filter && filter.sharedMesh != mesh) filter.sharedMesh = mesh;
                    break;
                }
            }
        }

        /// <summary>
        /// 按张角取 (或生成) 单位扇形柱网格
        /// </summary>
        /// <param name="angle">张角 (度)</param>
        /// <returns>网格</returns>
        private Mesh SectorMesh(float angle)
        {
            int degrees = Mathf.Clamp(Mathf.RoundToInt(angle), 1, 360);
            if (m_SectorMeshes.TryGetValue(degrees, out Mesh cached) && null != cached) return cached;

            Mesh mesh = BuildSectorMesh(degrees);
            m_SectorMeshes[degrees] = mesh;
            return mesh;
        }

        /// <summary>
        /// 生成单位扇形柱网格: 半径 1、高度 1、Y 居中, 朝向 +Z
        /// 上下两块扇形面 + 外侧弧面 + 两条径向侧壁; 三角形双面, 不依赖材质的 Cull 设置
        /// </summary>
        /// <param name="degrees">张角 (度)</param>
        /// <returns>网格</returns>
        private static Mesh BuildSectorMesh(int degrees)
        {
            // 每 10 度一段, 至少 2 段, 避免小张角退化成三角形
            int segments = Mathf.Max(2, Mathf.CeilToInt(degrees / 10f));
            int ring = segments + 1;

            var vertices = new List<Vector3>(ring * 2 + 2);
            var triangles = new List<int>(segments * 24);

            // 0: 上中心 / 1: 下中心 / 2 起: 上弧 / 2+ring 起: 下弧
            vertices.Add(new Vector3(0f, 0.5f, 0f));
            vertices.Add(new Vector3(0f, -0.5f, 0f));

            float half = degrees * 0.5f * Mathf.Deg2Rad;
            float step = degrees * Mathf.Deg2Rad / segments;

            for (int i = 0; i < ring; i++)
            {
                float angle = -half + step * i;
                vertices.Add(new Vector3(Mathf.Sin(angle), 0.5f, Mathf.Cos(angle)));
            }
            for (int i = 0; i < ring; i++)
            {
                float angle = -half + step * i;
                vertices.Add(new Vector3(Mathf.Sin(angle), -0.5f, Mathf.Cos(angle)));
            }

            const int topCenter = 0;
            const int bottomCenter = 1;
            int topRing = 2;
            int bottomRing = 2 + ring;

            void Triangle(int a, int b, int c)
            {
                triangles.Add(a);
                triangles.Add(b);
                triangles.Add(c);
                // 反面: 调试显示不区分正反, 双面保证任何视角都能看到
                triangles.Add(a);
                triangles.Add(c);
                triangles.Add(b);
            }

            for (int i = 0; i < segments; i++)
            {
                // 上下扇形面
                Triangle(topCenter, topRing + i, topRing + i + 1);
                Triangle(bottomCenter, bottomRing + i + 1, bottomRing + i);
                // 外侧弧面
                Triangle(topRing + i, bottomRing + i, bottomRing + i + 1);
                Triangle(topRing + i, bottomRing + i + 1, topRing + i + 1);
            }

            // 两条径向侧壁: 扇形中心到圆弧两端
            Triangle(topRing, bottomRing, bottomCenter);
            Triangle(topRing, bottomCenter, topCenter);
            Triangle(topRing + segments, bottomRing + segments, bottomCenter);
            Triangle(topRing + segments, bottomCenter, topCenter);

            var mesh = new Mesh();
            mesh.name = "ColliderDrawer Sector " + degrees;
            mesh.hideFlags = HideFlags.DontSave;
            mesh.SetVertices(vertices);
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateBounds();

            return mesh;
        }

        /// <summary>
        /// 取一个可视实例。同一个 Actor 固定沿用上一帧的实例, 这样某个碰撞盒消失、
        /// 列表顺位前移时不会把它的实例交给后面的碰撞盒; 真正发生换主时才瞬移, 不做插值。
        /// </summary>
        /// <param name="shape">几何体类型</param>
        /// <param name="owner">占用者 ActorID</param>
        private Visual Rent(int shape, ulong owner)
        {
            List<Visual> pool = m_Pools[shape];
            if (null == pool)
            {
                pool = new List<Visual>(8);
                m_Pools[shape] = pool;
            }

            Dictionary<ulong, Visual> owners = m_Owners[shape];
            if (null == owners)
            {
                owners = new Dictionary<ulong, Visual>(8);
                m_Owners[shape] = owners;
            }

            // 沿用自己上一帧的实例, 位置保持连续
            if (owners.TryGetValue(owner, out Visual visual) && false == visual.used)
            {
                visual.used = true;
                return visual;
            }

            // 否则复用一个本帧空闲的实例, 数量不足时才新建
            int index = m_Cursor[shape];
            while (index < pool.Count && pool[index].used) index++;

            if (index < pool.Count)
            {
                visual = pool[index];
            }
            else
            {
                visual = Create(shape);
                pool.Add(visual);
            }

            m_Cursor[shape] = index + 1;

            // 换主: 上一帧可能属于别的碰撞盒, 位置可能已经变远, 直接贴合而不是插值滑过去
            if (0 != visual.owner) owners.Remove(visual.owner);
            visual.owner = owner;
            owners[owner] = visual;
            visual.used = true;
            visual.snapped = false;
            if (false == visual.gameObject.activeSelf) visual.gameObject.SetActive(true);

            return visual;
        }

        /// <summary>
        /// 新建可视实例
        /// </summary>
        private Visual Create(int shape)
        {
            var visual = new Visual();
            Material material = MaterialOf(shape);

            switch (shape)
            {
                case SHAPE_BOX:
                    visual.gameObject = CreateVisualPrimitive(PrimitiveType.Cube, "Box", material, m_Root);
                    break;
                case SHAPE_SPHERE:
                    visual.gameObject = CreateVisualPrimitive(PrimitiveType.Sphere, "Sphere", material, m_Root);
                    break;
                case SHAPE_CYLINDER:
                    visual.gameObject = CreateVisualPrimitive(PrimitiveType.Cylinder, "Cylinder", material, m_Root);
                    break;
                case SHAPE_CAPSULE:
                {
                    visual.gameObject = new GameObject("Capsule");
                    visual.gameObject.hideFlags = HideFlags.DontSave;
                    visual.gameObject.transform.SetParent(m_Root, false);
                    visual.body = CreateVisualPrimitive(PrimitiveType.Cylinder, "Body", material, visual.gameObject.transform).transform;
                    visual.top = CreateVisualPrimitive(PrimitiveType.Sphere, "Top", material, visual.gameObject.transform).transform;
                    visual.bottom = CreateVisualPrimitive(PrimitiveType.Sphere, "Bottom", material, visual.gameObject.transform).transform;
                    break;
                }
                case SHAPE_SECTOR:
                {
                    // 扇形没有对应图元, 用运行时生成的网格
                    visual.gameObject = new GameObject("Sector");
                    visual.gameObject.hideFlags = HideFlags.DontSave;
                    visual.gameObject.transform.SetParent(m_Root, false);
                    visual.gameObject.AddComponent<MeshFilter>();

                    MeshRenderer meshRenderer = visual.gameObject.AddComponent<MeshRenderer>();
                    meshRenderer.sharedMaterial = material;
                    meshRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    meshRenderer.receiveShadows = false;
                    break;
                }
            }

            return visual;
        }

        /// <summary>
        /// 创建图元, 并立即禁用/销毁自带 Collider
        /// </summary>
        private static GameObject CreateVisualPrimitive(PrimitiveType type, string name, Material material, Transform parent)
        {
            GameObject go = GameObject.CreatePrimitive(type);
            go.name = name;
            go.hideFlags = HideFlags.DontSave;
            go.transform.SetParent(parent, false);
            go.transform.localScale = Vector3.one;

            Collider primitiveCollider = go.GetComponent<Collider>();
            if (null != primitiveCollider)
            {
                primitiveCollider.enabled = false;
                Destroy(primitiveCollider);
            }

            MeshRenderer meshRenderer = go.GetComponent<MeshRenderer>();
            if (null != meshRenderer)
            {
                meshRenderer.sharedMaterial = material;
                meshRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                meshRenderer.receiveShadows = false;
            }

            return go;
        }

        /// <summary>
        /// 每类形状一份共享材质, 只在首次创建时生成
        /// </summary>
        private Material MaterialOf(int shape)
        {
            Material material = m_Materials[shape];
            if (null != material) return material;

            material = new Material(FindShader());
            material.name = "ColliderDrawer " + shape;
            material.hideFlags = HideFlags.DontSave;
            ApplyColor(material, ColorOf(shape));
            m_Materials[shape] = material;
            return material;
        }

        private Color ColorOf(int shape) => shape switch
        {
            SHAPE_BOX => boxColor,
            SHAPE_SPHERE => sphereColor,
            SHAPE_CAPSULE => capsuleColor,
            SHAPE_CYLINDER => cylinderColor,
            SHAPE_SECTOR => sectorColor,
            _ => Color.magenta,
        };

        /// <summary>
        /// 半透明混合参数, 兼容内置管线与 URP
        /// </summary>
        private static void ApplyColor(Material material, Color color)
        {
            if (material.HasProperty("_Color")) material.SetColor("_Color", color);
            if (material.HasProperty("_BaseColor")) material.SetColor("_BaseColor", color);

            bool transparent = color.a < 0.999f;
            if (material.HasProperty("_Mode")) material.SetFloat("_Mode", transparent ? 2f : 0f);
            if (material.HasProperty("_Surface")) material.SetFloat("_Surface", transparent ? 1f : 0f);
            if (material.HasProperty("_SrcBlend")) material.SetInt("_SrcBlend", (int)(transparent ? UnityEngine.Rendering.BlendMode.SrcAlpha : UnityEngine.Rendering.BlendMode.One));
            if (material.HasProperty("_DstBlend")) material.SetInt("_DstBlend", (int)(transparent ? UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha : UnityEngine.Rendering.BlendMode.Zero));
            if (material.HasProperty("_ZWrite")) material.SetInt("_ZWrite", transparent ? 0 : 1);

            material.SetOverrideTag("RenderType", transparent ? "Transparent" : "Opaque");
            material.DisableKeyword("_ALPHATEST_ON");
            material.DisableKeyword("_ALPHAPREMULTIPLY_ON");
            if (transparent)
            {
                material.EnableKeyword("_ALPHABLEND_ON");
                material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            }
            else
            {
                material.DisableKeyword("_ALPHABLEND_ON");
                material.DisableKeyword("_SURFACE_TYPE_TRANSPARENT");
            }

            material.renderQueue = transparent
                ? (int)UnityEngine.Rendering.RenderQueue.Transparent
                : (int)UnityEngine.Rendering.RenderQueue.Geometry;
        }

        private static Shader FindShader()
        {
            bool scriptable = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline != null;
            if (scriptable)
            {
                Shader shader = Shader.Find("Universal Render Pipeline/Unlit");
                if (null != shader) return shader;
                shader = Shader.Find("Universal Render Pipeline/Simple Lit");
                if (null != shader) return shader;
            }

            Shader fallback = Shader.Find("Unlit/Color");
            if (null != fallback) return fallback;
            fallback = Shader.Find("Sprites/Default");
            if (null != fallback) return fallback;

            return Shader.Find("Hidden/InternalErrorShader");
        }

        /// <summary>
        /// 隐藏本帧没用到的实例
        /// </summary>
        private void HideUnused()
        {
            for (int shape = 1; shape < SHAPE_COUNT; shape++)
            {
                List<Visual> pool = m_Pools[shape];
                if (null == pool) continue;

                Dictionary<ulong, Visual> owners = m_Owners[shape];

                for (int i = 0; i < pool.Count; i++)
                {
                    Visual visual = pool[i];
                    if (visual.used) continue;

                    // 释放主人占用, 避免同一 Actor 下次出现时误认为实例还在原位
                    if (0 != visual.owner)
                    {
                        if (null != owners) owners.Remove(visual.owner);
                        visual.owner = 0;
                    }

                    GameObject go = visual.gameObject;
                    if (null != go && go.activeSelf) go.SetActive(false);
                }
            }
        }

        private void HideAll()
        {
            for (int shape = 1; shape < SHAPE_COUNT; shape++)
            {
                List<Visual> pool = m_Pools[shape];
                if (null == pool) continue;
                for (int i = 0; i < pool.Count; i++)
                {
                    Visual visual = pool[i];
                    visual.used = false;
                    visual.owner = 0;
                    GameObject go = visual.gameObject;
                    if (null != go && go.activeSelf) go.SetActive(false);
                }

                Dictionary<ulong, Visual> owners = m_Owners[shape];
                if (null != owners) owners.Clear();
            }
        }

        private void OnDestroy()
        {
            // 图元都是本节点的子物体, 随节点一起销毁, 这里只需回收材质
            for (int shape = 1; shape < SHAPE_COUNT; shape++)
            {
                Material material = m_Materials[shape];
                if (null != material) Destroy(material);
                m_Materials[shape] = null;

                List<Visual> pool = m_Pools[shape];
                if (null != pool) pool.Clear();

                Dictionary<ulong, Visual> owners = m_Owners[shape];
                if (null != owners) owners.Clear();
            }

            // 扇形网格是运行时生成的, 需要手动销毁
            foreach (Mesh mesh in m_SectorMeshes.Values)
            {
                if (null != mesh) Destroy(mesh);
            }
            m_SectorMeshes.Clear();

            m_Root = null;
            m_Stage = null;
        }

        private static Vector3 ToVector3(FPVector3 value) =>
            new Vector3(value.X.AsFloat(), value.Y.AsFloat(), value.Z.AsFloat());

        /// <summary>逻辑层欧拉角单位为度</summary>
        private static Quaternion ToQuaternion(FPVector3 euler) =>
            Quaternion.Euler(euler.X.AsFloat(), euler.Y.AsFloat(), euler.Z.AsFloat());
    }
}
