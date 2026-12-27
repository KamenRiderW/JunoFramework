using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 固定测试场景的驱动器：在真实物理里逐层验证相机遮挡、射线、玩家/敌人/机关碰撞和触发器，
    /// 并用故意错放层、临时关矩阵的负例证明检查会红。结果看 [LayerPhysicsMappingTest] 日志。
    /// </summary>
    public sealed class LayerPhysicsMappingTestRunner : MonoBehaviour
    {
        const string Tag = "[LayerPhysicsMappingTest]";
        const int ExpectedPlayer = 13;
        const int ExpectedEnemy = 23;
        const int ExpectedCollider = 28;
        const int ExpectedCheckpoint = 29;
        const int ExpectedAvoid = 26;
        const int ExpectedCameraCollider = 27;
        const int ExpectedEnvironment = 17;
        const int ExpectedProps = 25;

        readonly List<string> _lines = new List<string>();
        int _pass, _fail;
        GameObject _rig;

        [SerializeField] Material _material;

        void Awake()
        {
            Application.runInBackground = true;
        }

        IEnumerator Start()
        {
            yield return null;
            _lines.Clear();
            _pass = _fail = 0;
            Log("开始：固定测试场景（真实物理）");
            BuildRig();
            yield return null;
            CaptureScreenshot();

            LayersAndTag();
            CameraOcclusion();
            EnvironmentRay();
            StaticMatrix();

            yield return NegativeMatrixPlayerVsCollider();
            yield return PositiveCollisions();
            yield return TriggerMappings();

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            _lines.Add(summary);
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);

            WriteResult();
            bool noQuit = Environment.GetEnvironmentVariable("JUNOFRAMEWORK_LAYER_MAPPING_NO_QUIT") == "1";
            bool forceQuit = Environment.GetEnvironmentVariable("JUNOFRAMEWORK_LAYER_MAPPING_FORCE_QUIT") == "1";
            if ((Application.isBatchMode || forceQuit) && !noQuit)
            {
                yield return null;
                Application.Quit(_fail == 0 ? 0 : 1);
            }
        }

        void CaptureScreenshot()
        {
            string path = Environment.GetEnvironmentVariable("JUNOFRAMEWORK_LAYER_MAPPING_SCREENSHOT");
            if (string.IsNullOrEmpty(path) || Application.isBatchMode) return;
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                ScreenCapture.CaptureScreenshot(path);
                Log($"截图写到 {path}");
            }
            catch (Exception e)
            {
                Log($"截图失败（不影响判定）：{e.Message}");
            }
        }

        void LayersAndTag()
        {
            var expected = new Dictionary<string, int>
            {
                { "Skybox", 12 }, { "Player", 13 }, { "PostProcessing", 14 }, { "SetDressing", 15 },
                { "Navmesh", 16 }, { "Environment", 17 }, { "Characters", 18 }, { "Vegetation", 19 },
                { "Effects", 20 }, { "Ragdoll", 21 }, { "Terrain", 22 }, { "Enemy", 23 },
                { "Cameras", 24 }, { "Props", 25 }, { "Avoid", 26 }, { "CameraCollider", 27 },
                { "Collider", 28 }, { "Checkpoint", 29 }, { "DoNotDraw", 30 }, { "Level", 31 },
            };
            var wrong = expected.Where(p => LayerMask.NameToLayer(p.Key) != p.Value)
                .Select(p => $"{p.Key} 应为 {p.Value}，实际 {LayerMask.NameToLayer(p.Key)}").ToList();
            Check(wrong.Count == 0, $"20 个目标层名都在约定索引（{expected.Count - wrong.Count}/{expected.Count}）" +
                                    (wrong.Count > 0 ? "：" + string.Join("；", wrong.Take(5)) : ""));

            Check(LayerMask.NameToLayer("Vehicles") < 0 && LayerMask.NameToLayer("WaterGeometry") < 0,
                "合并掉的 Vehicles、WaterGeometry 不是单独层");
            Check(LayerMask.GetMask("CameraCollider") == 1 << ExpectedCameraCollider,
                $"LayerMask.GetMask(CameraCollider) = {LayerMask.GetMask("CameraCollider"):x8}");

            var probe = new GameObject("TagProbe");
            bool tagOk = false;
            try
            {
                probe.tag = "FlythroughCam";
                tagOk = probe.CompareTag("FlythroughCam") && GameObject.FindGameObjectWithTag("FlythroughCam") != null;
            }
            catch (UnityException e)
            {
                Log($"设置 FlythroughCam 标签抛异常：{e.GetType().Name} {e.Message}");
            }
            Destroy(probe);
            Check(tagOk, "FlythroughCam 标签存在且能设置、能按标签找到");
        }

        void CameraOcclusion()
        {
            BuildRig();
            // JunoFramework 的 AutoSyncTransforms 是 0（示例是 1，4a 不改全局）：查询前显式同步一次，
            // 否则刚摆好的碰撞体在物理里还在原位，射线会假阴性（这也是固定用例要抓的坑）。
            Physics.SyncTransforms();
            var cam = _rig.transform.Find("TestCamera").GetComponent<Camera>();
            var blocker = _rig.transform.Find("CameraBlocker").gameObject;
            Vector3 from = cam.transform.position;
            Vector3 to = _rig.transform.Find("CameraTarget").position;
            int mask = 1 << ExpectedCameraCollider;
            bool hit = Physics.Linecast(from, to, out RaycastHit info, mask, QueryTriggerInteraction.Ignore);
            Check(hit && info.collider.gameObject == blocker,
                $"相机遮挡射线（mask=CameraCollider）命中 CameraBlocker：hit={hit}，实际={(hit ? info.collider.name : "无")}");

            blocker.layer = ExpectedPlayer; // 负例：遮挡物错放到 Player
            bool wrongHit = Physics.Linecast(from, to, out _, mask, QueryTriggerInteraction.Ignore);
            Check(!wrongHit, "负例：遮挡物错放到 Player 后相机遮挡射线打不到（预期红）");
            blocker.layer = ExpectedCameraCollider;
            Check(Physics.Linecast(from, to, out _, mask, QueryTriggerInteraction.Ignore),
                "遮挡物放回 CameraCollider 后射线恢复命中");
        }

        void EnvironmentRay()
        {
            Physics.SyncTransforms(); // AutoSyncTransforms=0：先同步再查（同相机遮挡用例）
            int mask = 1 << ExpectedEnvironment;
            bool hit = Physics.Raycast(new Vector3(12f, 5f, 0f), Vector3.down, out RaycastHit info, 20f, mask,
                QueryTriggerInteraction.Ignore);
            Check(hit && info.collider.name == "Ground" && info.collider.gameObject.layer == ExpectedEnvironment,
                $"Environment 射线向下命中地面：hit={hit}，实际={(hit ? info.collider.name : "无")}");

            bool wrongMask = Physics.Raycast(new Vector3(12f, 5f, 0f), Vector3.down, out _, 20f,
                1 << ExpectedPlayer, QueryTriggerInteraction.Ignore);
            Check(!wrongMask, "负例：用 Player mask 射线打地面打不到（层/遮罩映射错会红）");
        }

        void StaticMatrix()
        {
            Check(Physics.GetIgnoreLayerCollision(ExpectedPlayer, ExpectedEnemy),
                "矩阵检查：Player 与 Enemy 忽略");
            Check(!Physics.GetIgnoreLayerCollision(ExpectedPlayer, ExpectedCollider),
                "矩阵检查：Player 与 Collider 碰撞");
            Check(Physics.GetIgnoreLayerCollision(ExpectedCameraCollider, ExpectedEnvironment),
                "矩阵检查：CameraCollider 与 Environment 忽略");
            Check(!Physics.GetIgnoreLayerCollision(ExpectedCameraCollider, 24),
                "矩阵检查：CameraCollider 与 Cameras 碰撞");
        }

        IEnumerator NegativeMatrixPlayerVsCollider()
        {
            Physics.IgnoreLayerCollision(ExpectedPlayer, ExpectedCollider, true);
            Check(Physics.GetIgnoreLayerCollision(ExpectedPlayer, ExpectedCollider),
                "负例：临时把 Player×Collider 设成忽略（准备验证碰撞检查会红）");
            var ball = SpawnBall("NegativePlayerBall", ExpectedPlayer, new Vector3(-6f, 3f, 0f));
            var probe = ball.AddComponent<CollisionProbe>();
            yield return WaitFixed(80);
            Check(!probe.Hit("PlayerPlatform"),
                $"负例：矩阵错成忽略后玩家球穿过 Collider 平台（碰到的：{probe.Describe()}）");
            Destroy(ball);

            Physics.IgnoreLayerCollision(ExpectedPlayer, ExpectedCollider, false);
            Check(!Physics.GetIgnoreLayerCollision(ExpectedPlayer, ExpectedCollider),
                "负例结束后恢复 Player×Collider 碰撞");
        }

        IEnumerator PositiveCollisions()
        {
            var player = SpawnBall("PlayerBall", ExpectedPlayer, new Vector3(-6f, 3f, 0f));
            var playerProbe = player.AddComponent<CollisionProbe>();
            var enemy = SpawnBall("EnemyBall", ExpectedEnemy, new Vector3(0f, 3f, 0f));
            var enemyProbe = enemy.AddComponent<CollisionProbe>();
            var prop = SpawnBall("PropBall", ExpectedProps, new Vector3(6f, 3f, 0f));
            var propProbe = prop.AddComponent<CollisionProbe>();
            var enemyOnPlayerPlatform = SpawnBall("EnemyOnPlayerPlatform", ExpectedEnemy, new Vector3(-10f, 3f, 0f));
            var enemyOnPlayerProbe = enemyOnPlayerPlatform.AddComponent<CollisionProbe>();

            yield return WaitFixed(110);

            Check(playerProbe.Hit("PlayerPlatform"), $"玩家（Player）落到机关平台（Collider）：{playerProbe.Describe()}");
            Check(enemyProbe.Hit("EnemyPlatform"), $"敌人（Enemy）落到机关平台（Collider）：{enemyProbe.Describe()}");
            Check(propProbe.Hit("PropPlatform"), $"机关/道具（Props）落到机关平台（Collider）：{propProbe.Describe()}");
            Check(!enemyOnPlayerProbe.Hit("PlayerLayerPlatform"),
                $"矩阵负例：敌人球穿过 Player 层平台（Player×Enemy 忽略）：{enemyOnPlayerProbe.Describe()}");
            Check(enemyOnPlayerProbe.Hit("Ground"),
                $"穿过 Player 层平台的敌人球最终落到 Environment 地面：{enemyOnPlayerProbe.Describe()}");

            Destroy(player); Destroy(enemy); Destroy(prop); Destroy(enemyOnPlayerPlatform);
        }

        IEnumerator TriggerMappings()
        {
            var checkpoint = SpawnMover("CheckpointBall", ExpectedPlayer, new Vector3(10f, 1.2f, -3f), Vector3.forward * 6f);
            var checkpointProbe = checkpoint.AddComponent<TriggerProbe>();
            var avoid = SpawnMover("AvoidBall", ExpectedPlayer, new Vector3(14f, 1.2f, -3f), Vector3.forward * 6f);
            var avoidProbe = avoid.AddComponent<TriggerProbe>();

            yield return WaitFixed(80);

            Check(checkpointProbe.Hit("CheckpointTrigger"),
                $"Player 进入 Checkpoint 触发器触发 OnTriggerEnter：{checkpointProbe.Describe()}");
            Check(!avoidProbe.Hit("AvoidTrigger"),
                $"矩阵负例：Player 不触发 Avoid 触发器（Checkpoint×Player 有、Avoid×Player 无）：{avoidProbe.Describe()}");

            Destroy(checkpoint); Destroy(avoid);
        }

        void BuildRig()
        {
            if (_rig != null) return;
            _rig = new GameObject("LayerPhysicsMappingRig");

            var ground = GameObject.CreatePrimitive(PrimitiveType.Cube);
            ground.name = "Ground";
            ground.layer = ExpectedEnvironment;
            ground.transform.SetParent(_rig.transform, false);
            ground.transform.position = new Vector3(0f, -0.5f, 0f);
            ground.transform.localScale = new Vector3(60f, 1f, 60f);
            Paint(ground, new Color(0.22f, 0.26f, 0.22f));

            Platform("PlayerPlatform", -6f, ExpectedCollider);
            Platform("EnemyPlatform", 0f, ExpectedCollider);
            Platform("PropPlatform", 6f, ExpectedCollider);
            Platform("PlayerLayerPlatform", -10f, ExpectedPlayer);

            Trigger("CheckpointTrigger", new Vector3(10f, 1f, 0f), ExpectedCheckpoint);
            Trigger("AvoidTrigger", new Vector3(14f, 1f, 0f), ExpectedAvoid);

            var target = new GameObject("CameraTarget");
            target.transform.SetParent(_rig.transform, false);
            target.transform.position = new Vector3(0f, 1f, 0f);

            var blocker = GameObject.CreatePrimitive(PrimitiveType.Cube);
            blocker.name = "CameraBlocker";
            blocker.layer = ExpectedCameraCollider;
            blocker.transform.SetParent(_rig.transform, false);
            blocker.transform.position = new Vector3(0f, 1.5f, -5f);
            blocker.transform.localScale = new Vector3(3f, 3f, 0.5f);
            Paint(blocker, new Color(0.85f, 0.25f, 0.2f));

            var camGo = new GameObject("TestCamera");
            camGo.transform.SetParent(_rig.transform, false);
            camGo.transform.position = new Vector3(0f, 1.5f, -10f);
            camGo.transform.LookAt(target.transform.position);
            var cam = camGo.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.15f, 0.18f, 0.22f);

            var lightGo = new GameObject("TestLight");
            lightGo.transform.SetParent(_rig.transform, false);
            lightGo.transform.rotation = Quaternion.Euler(50f, -30f, 0f);
            var light = lightGo.AddComponent<Light>();
            light.type = LightType.Directional;
            light.intensity = 1.2f;
        }

        void Platform(string name, float x, int layer)
        {
            var platform = GameObject.CreatePrimitive(PrimitiveType.Cube);
            platform.name = name;
            platform.layer = layer;
            platform.transform.SetParent(_rig.transform, false);
            platform.transform.position = new Vector3(x, 0.25f, 0f);
            platform.transform.localScale = new Vector3(3f, 0.5f, 3f);
            Paint(platform, new Color(0.55f, 0.55f, 0.6f));
        }

        void Trigger(string name, Vector3 position, int layer)
        {
            var trigger = GameObject.CreatePrimitive(PrimitiveType.Cube);
            trigger.name = name;
            trigger.layer = layer;
            trigger.transform.SetParent(_rig.transform, false);
            trigger.transform.position = position;
            trigger.transform.localScale = new Vector3(2f, 2f, 2f);
            trigger.GetComponent<BoxCollider>().isTrigger = true;
            Paint(trigger, layer == ExpectedCheckpoint ? new Color(0.2f, 0.8f, 0.3f) : new Color(0.8f, 0.4f, 0.1f));
        }

        GameObject SpawnBall(string name, int layer, Vector3 position)
        {
            var ball = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            ball.name = name;
            ball.layer = layer;
            ball.transform.SetParent(_rig.transform, false);
            ball.transform.position = position;
            ball.transform.localScale = Vector3.one;
            Paint(ball, BallColor(layer));
            var body = ball.AddComponent<Rigidbody>();
            body.mass = 1f;
            return ball;
        }

        static Color BallColor(int layer) =>
            layer == ExpectedPlayer ? new Color(0.2f, 0.5f, 1f) :
            layer == ExpectedEnemy ? new Color(0.9f, 0.2f, 0.2f) :
            layer == ExpectedProps ? new Color(0.95f, 0.8f, 0.2f) :
            new Color(0.7f, 0.7f, 0.75f);

        /// <summary>给测试物体上色：开发包里默认材质是内置管的（URP 下会变粉），场景里挂一份 URP 材质。</summary>
        void Paint(GameObject go, Color color)
        {
            var renderer = go.GetComponent<Renderer>();
            if (renderer == null) return;
            if (_material == null)
            {
                Shader shader = Shader.Find("Universal Render Pipeline/Lit");
                if (shader == null) return;
                _material = new Material(shader);
            }
            renderer.sharedMaterial = _material;
            var block = new MaterialPropertyBlock();
            block.SetColor("_BaseColor", color);
            renderer.SetPropertyBlock(block);
        }

        GameObject SpawnMover(string name, int layer, Vector3 position, Vector3 velocity)
        {
            var ball = SpawnBall(name, layer, position);
            var body = ball.GetComponent<Rigidbody>();
            body.useGravity = false;
            body.velocity = velocity;
            return ball;
        }

        static IEnumerator WaitFixed(int frames)
        {
            for (int i = 0; i < frames; i++) yield return new WaitForFixedUpdate();
        }

        void Check(bool ok, string message)
        {
            if (ok)
            {
                _pass++;
                Log($"PASS: {message}");
            }
            else
            {
                _fail++;
                string line = $"FAIL: {message}";
                _lines.Add(line);
                Debug.LogError($"{Tag} {line}");
            }
        }

        void Log(string message)
        {
            _lines.Add(message);
            Debug.Log($"{Tag} {message}");
        }

        void WriteResult()
        {
            string path = Environment.GetEnvironmentVariable("JUNOFRAMEWORK_LAYER_MAPPING_RESULT");
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, string.Join("\n", _lines), new UTF8Encoding(false));
                Log($"结果已写到 {path}");
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} 写结果失败：{e.Message}");
            }
        }
    }

    /// <summary>记录真实碰撞事件，供固定测试场景断言“碰没碰到某个对象”。</summary>
    public sealed class CollisionProbe : MonoBehaviour
    {
        readonly List<string> _hits = new List<string>();
        public bool Hit(string name) => _hits.Contains(name);
        public string Describe() => _hits.Count == 0 ? "什么都没碰到" : string.Join("、", _hits);
        void OnCollisionEnter(Collision collision) => _hits.Add(collision.collider.name);
    }

    /// <summary>记录真实触发器事件，供固定测试场景断言“触发/没触发”。</summary>
    public sealed class TriggerProbe : MonoBehaviour
    {
        readonly List<string> _hits = new List<string>();
        public bool Hit(string name) => _hits.Contains(name);
        public string Describe() => _hits.Count == 0 ? "什么都没触发" : string.Join("、", _hits);
        void OnTriggerEnter(Collider other) => _hits.Add(other.name);
    }
}
