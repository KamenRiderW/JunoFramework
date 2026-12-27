using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using JunoFramework.Game.UI;
using JunoFramework.Game.UI.Controls;
using TMPro;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：看生成界面做出的窗口结构对不对、人改过的不覆盖，布局描述的每种写错都报出来。
    /// 查的是按布局描述生成界面的 UiPrefabBuilder；菜单 JunoFramework/自检工具/正反例：按布局描述生成界面，结果看 [UiPrefabBuilderCheckTest] 日志
    /// （最后一行是 PASS / FAIL 数）。界面类用框架的确认框 ConfirmPopup；生成到 Assets/Prefabs/Test/UiPrefabBuilderCheck/（不进 Addressables），测完删掉。
    /// 正例查生成的结构（暗底、SafeArea、文字、按钮、九宫格、药丸形按钮、只横向拉伸的大小、列表、口子、字段、层）、没改过的能重新生成、人改过的拒绝覆盖也不删、点暗底关闭的按钮在 SafeArea 里，
    /// 真放进 Addressables（框架的 UI_Common 组，测完去掉条目）；节点 sprite 写 asset:/完整 Assets/... 路径也能加载（测试夹具在 Assets/Textures/Test/UI/）；反例每种写错各报一条，真去生成的（含生成时才查得出的）不留下文件和记录。
    /// 加不上组件的那一例 Unity 会在 Console 打一条 "Can't add 'RawImage'…"，是故意的。
    /// </summary>
    public static class UiPrefabBuilderCheckTest
    {
        const string Tag = "[UiPrefabBuilderCheckTest]";
        const string Folder = "Assets/Prefabs/Test/UiPrefabBuilderCheck";
        /// <summary>测试里要用的界面分组：框架自己的（游戏的 UI 组拷走框架后没有，只带框架层建新项目时发现的）。</summary>
        const string FrameworkUiGroup = "UI_Common";
        static int _pass, _fail;

        public static void Run()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                Debug.LogError($"{Tag} 先退出 Play。");
                return;
            }
            _pass = _fail = 0;
            string created = null;
            try
            {
                created = CreateFolders(Folder);
                AssetPaths();
                Good();
                Failures();
                Errors();
                Addressables();
            }
            finally
            {
                // 真放进 Addressables 的那一例留下的条目也去掉（文件夹删了条目还会挂在分组里）
                var settings = AddressableAssetSettingsDefaultObject.Settings;
                bool removed = false;
                foreach (var guid in AssetDatabase.FindAssets("t:Prefab", new[] { Folder }))
                {
                    UiPrefabBuilder.ForgetRecord(AssetDatabase.GUIDToAssetPath(guid));
                    if (settings != null && settings.FindAssetEntry(guid) != null) removed |= settings.RemoveAssetEntry(guid);
                }
                if (removed)
                {
                    AssetDatabase.SaveAssets();
                    AssetKeysGenerator.Generate(settings);
                }
                AssetDatabase.DeleteAsset(created ?? Folder);
            }
            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        /// <summary>
        /// 建 path 和它不存在的上级文件夹（拷走框架的项目里没有 Assets/Prefabs/Test，只带框架层建新项目时发现的）。
        /// 返回最上面那个新建的（测完删它就把自己建的都删了）；都已经有了返回 null。
        /// </summary>
        internal static string CreateFolders(string path)
        {
            string created = null;
            var parts = path.Split('/');
            string current = parts[0];
            for (int i = 1; i < parts.Length; i++)
            {
                string next = current + "/" + parts[i];
                if (!AssetDatabase.IsValidFolder(next))
                {
                    AssetDatabase.CreateFolder(current, parts[i]);
                    created ??= next;
                }
                current = next;
            }
            return created;
        }

        /// <summary>能生成的描述：确认框的四个字段、一个关闭按钮、一个列表、一个口子里加的组件。</summary>
        static JObject Spec(string name = "Good") => JObject.Parse((@"{
  'name': '" + name + @"', 'panel': 'ConfirmPopup', 'folder': '" + Folder + @"', 'preload': [],
  'fields': { '_title': 'Box/Title', '_message': 'Box/Message', '_okButton': 'Box/Ok', '_cancelButton': 'Box/Cancel' },
  'nodes': [ { 'name': 'Box', 'type': 'image', 'sprite': 'Panels/PanelGrey', 'size': [600, 500], 'children': [
    { 'name': 'Title', 'type': 'text', 'anchor': 'top-stretch', 'pos': [0, -52], 'size': [-48, 64], 'style': 'PopupTitle', 'fontSize': 40, 'keys': ['Common.Ok', 'Common.Cancel'] },
    { 'name': 'Message', 'type': 'text', 'anchor': 'stretch', 'size': [-64, -208], 'style': 'PopupBody', 'fontSize': 26, 'wrap': true, 'autoSize': false, 'keys': ['Common.Ok'], 'sample': 'Message' },
    { 'name': 'Count', 'type': 'text', 'pos': [0, 40], 'size': [200, 40], 'style': 'PopupBody', 'fontSize': 24, 'sample': '12 / 30' },
    { 'name': 'Band', 'type': 'image', 'sprite': 'Panels/SlotGreen', 'anchor': 'top-stretch', 'pos': [0, -120] },
    { 'name': 'Coin', 'type': 'image', 'sprite': 'Icons/IconCoin', 'pos': [0, 100], 'size': [36, 36],
      'components': [ { 'type': 'UnityEngine.UI.LayoutElement', 'fields': { 'm_MinWidth': 12 } },
                      { 'type': 'UnityEngine.UI.ScrollRect', 'fields': { 'm_Content': 'Box/Holder/Inner', 'm_Vertical': false } } ] },
    { 'name': 'Holder', 'type': 'empty', 'pos': [0, 160], 'size': [100, 40],
      'children': [ { 'name': 'Inner', 'type': 'empty', 'size': [100, 40],
                      'components': [ { 'type': 'UnityEngine.UI.Image', 'fields': { 'm_Sprite': 'asset:Assets/Textures/UI/Icons/IconCoin.png' } } ] } ],
      'components': [ { 'type': 'UnityEngine.UI.ScrollRect', 'fields': { 'm_Content': 'Box/Holder/Inner', 'm_Horizontal': false } } ] },
    { 'name': 'List', 'type': 'list', 'pos': [0, -60], 'size': [500, 100], 'item': { 'type': 'image', 'sprite': 'Panels/SlotGreen', 'size': [480, 40],
      'children': [ { 'name': 'Name', 'type': 'text', 'anchor': 'stretch', 'style': 'PopupBody', 'fontSize': 20, 'keys': ['Common.Ok'] } ] } },
    { 'name': 'Cancel', 'type': 'button', 'role': 'close', 'sprite': 'Buttons/ButtonRed', 'anchor': [0, 0, 0.5, 0], 'pos': [10, 60], 'size': [-44, 64],
      'graySprite': 'Buttons/ButtonGrey', 'grayStyle': 'ButtonGray',
      'children': [ { 'name': 'Label', 'type': 'text', 'anchor': 'stretch', 'size': [-24, 0], 'style': 'ButtonRed', 'fontSize': 28, 'key': 'Common.Cancel' } ] },
    { 'name': 'Ok', 'type': 'button', 'sprite': 'Buttons/ButtonGreen', 'anchor': [0.5, 0, 1, 0], 'pos': [-10, 60], 'size': [-44, 64], 'sound': 'none',
      'children': [ { 'name': 'Label', 'type': 'text', 'anchor': 'stretch', 'size': [-24, 0], 'style': 'ButtonGreen', 'fontSize': 28, 'key': 'Common.Ok' } ] }
  ] } ]
}").Replace('\'', '"'));

        static UiPrefabBuilder.Result Build(JObject spec, bool validateOnly = false, bool addressables = false) =>
            UiPrefabBuilder.BuildFromJson(spec.ToString(), new UiPrefabBuilder.Options { Addressables = addressables, ValidateOnly = validateOnly, Quiet = true });

        /// <summary>药丸形按钮的 ppum（UiPrefabBuilder 的算法）：九宫格上边 + 下边，按 100 / PPU 折算，再除以高度。</summary>
        static float PillPpum(Sprite sprite, float height) =>
            (sprite.border.y + sprite.border.w) * (100f / sprite.pixelsPerUnit) / Mathf.Max(1f, height);

        const string SpriteFixture = "Assets/Textures/Test/UI/TestIconSprite.png";
        const string NotSpriteFixture = "Assets/Textures/Test/UI/TestPanelNotSprite.png";

        /// <summary>节点 sprite 的测试路径口子：asset: 前缀和完整 Assets/... 路径按原路径加载；无前缀仍拼 Assets/Textures/UI/。</summary>
        static void AssetPaths()
        {
            var fixture = AssetDatabase.LoadAssetAtPath<Sprite>(SpriteFixture);
            var importer = AssetImporter.GetAtPath(SpriteFixture) as TextureImporter;
            Check(fixture != null, $"测试夹具 {SpriteFixture} 导入成了 Sprite");
            // 锁住夹具几何：PNG 或导入设置漂了就直接报，不让 mockup 比较悄悄换个尺寸继续过
            Check(fixture != null && importer != null &&
                  fixture.rect == new Rect(0f, 0f, 64f, 64f) && Mathf.Approximately(fixture.pixelsPerUnit, 100f) &&
                  importer.spritePivot == new Vector2(0.5f, 0.5f) && importer.spriteBorder == Vector4.zero,
                $"测试夹具 {SpriteFixture} 的几何锁住：rect 64×64、PPU 100、pivot 0.5/0.5、border 0");

            var prefixed = Build(WithSprite(Spec("AssetPrefix"), UiPrefabBuilder.AssetPrefix + SpriteFixture), true);
            Check(prefixed.Ok, $"节点 sprite 写 asset: 路径能加载夹具（只查）：{string.Join("；", prefixed.Errors)}");
            var full = Build(WithSprite(Spec("AssetFull"), SpriteFixture), true);
            Check(full.Ok, $"节点 sprite 写完整 Assets/ 路径能加载夹具（只查）：{string.Join("；", full.Errors)}");

            var built = Build(WithSprite(Spec("AssetBound"), UiPrefabBuilder.AssetPrefix + SpriteFixture));
            string path = Folder + "/AssetBound.prefab";
            var root = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            var image = root != null ? root.transform.Find("SafeArea/Box/Coin")?.GetComponent<Image>() : null;
            Check(built.Ok && image != null && image.sprite == fixture, $"asset: 夹具路径真绑到 Image.sprite 上：{string.Join("；", built.Errors)}");
            Check(UiPrefabBuilder.Delete(path, out string deleteProblem) && !File.Exists(path), $"测试生成的 AssetBound.prefab 删掉：{deleteProblem}");

            Expect("asset: 路径不存在", Build(WithSprite(Spec("AssetMissing"), UiPrefabBuilder.AssetPrefix + "Assets/Textures/Test/UI/NoSuchFixture.png"), true), "不存在");
        }

        static JObject WithSprite(JObject spec, string sprite)
        {
            Node(spec, "Box/Coin")["sprite"] = sprite;
            return spec;
        }

        static void Good()
        {
            var result = Build(Spec());
            string path = Folder + "/Good.prefab";
            var root = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            Check(result.Ok && root != null, $"能生成：{(result.Ok ? path : string.Join("；", result.Errors))}");
            if (root == null) return;

            var dim = root.GetComponent<Image>();
            Check(root.GetComponent<ConfirmPopup>() != null && dim != null && dim.raycastTarget && dim.color.a > 0.5f && dim.color.r == 0f && root.GetComponent<Canvas>() == null,
                "根节点：挂界面类、暗底挡点击、不带画布");
            var safeArea = root.transform.Find("SafeArea");
            Check(safeArea != null && safeArea.GetComponent<SafeAreaFitter>() != null, "SafeArea 挂 SafeAreaFitter");
            var box = root.transform.Find("SafeArea/Box").GetComponent<Image>();
            Check(box.type == Image.Type.Sliced && !box.raycastTarget, "设了九宫格的切图用 Sliced，图片不接收点击");
            var coin = root.transform.Find("SafeArea/Box/Coin");
            var element = coin.GetComponent<LayoutElement>();
            Check(coin.GetComponent<Image>().type == Image.Type.Simple && element != null && Mathf.Approximately(element.minWidth, 12f), "没设九宫格的按原比例缩放用 Simple；口子加的组件和字段");
            var holder = root.transform.Find("SafeArea/Box/Holder")?.GetComponent<ScrollRect>();
            Check(holder != null && holder.content == root.transform.Find("SafeArea/Box/Holder/Inner") && !holder.horizontal, "口子加的组件的字段能绑自己的子节点（子节点建好以后才加组件）");
            var coinScroll = coin.GetComponent<ScrollRect>();
            Check(coinScroll != null && coinScroll.content == root.transform.Find("SafeArea/Box/Holder/Inner") && !coinScroll.vertical,
                "口子加的组件的字段能绑后面才建的节点（整棵树建完以后才挂口子组件）");
            var innerImage = root.transform.Find("SafeArea/Box/Holder/Inner")?.GetComponent<Image>();
            Check(innerImage != null && innerImage.sprite == AssetDatabase.LoadAssetAtPath<Sprite>("Assets/Textures/UI/Icons/IconCoin.png"),
                "口子组件的 Sprite 字段写 asset:….png 取的是 Sprite（PNG 的主资源是 Texture2D）");
            var band = (RectTransform)root.transform.Find("SafeArea/Box/Band");
            Check(band != null && band.anchorMin == new Vector2(0f, 1f) && band.anchorMax == Vector2.one && band.sizeDelta == new Vector2(0f, 58f),
                $"只横向拉伸、不写 size 的图片：宽度跟着锚点框，高度是切图的原大小 58（{band?.sizeDelta}）");
            var bandSprite = band != null ? band.GetComponent<Image>().sprite : null;
            Check(bandSprite != null && Mathf.Approximately(bandSprite.rect.width, 192f) && Mathf.Approximately(bandSprite.rect.height, 58f),
                $"SlotGreen 切图原大小 192×58（水平拉伸时宽度跟锚点框；{bandSprite?.rect.size}）");

            var title = root.transform.Find("SafeArea/Box/Title");
            var titleText = title.GetComponent<TextMeshProUGUI>();
            var titleLocalized = title.GetComponent<UiLocalizedText>();
            Check(title.GetComponent<UiTextStyle>()?.Style == "PopupTitle" && !titleText.raycastTarget && titleText.enableAutoSizing &&
                  Mathf.Approximately(titleText.fontSizeMin, 28f) && titleLocalized.Mode == UiLocalizedText.Source.Code && titleLocalized.PossibleKeys.Count == 2,
                "代码设置的文字：样式、不接收点击、自动缩小下限是字号的 0.7、可能显示的 key");
            var label = root.transform.Find("SafeArea/Box/Cancel/Label").GetComponent<UiLocalizedText>();
            Check(label.Mode == UiLocalizedText.Source.Key && label.Key.Key == "Common.Cancel", "固定文字：来源是文本表的 key");
            var count = root.transform.Find("SafeArea/Box/Count");
            Check(count.GetComponent<UiLocalizedText>() == null && count.GetComponent<TextMeshProUGUI>().text == "12 / 30", "只有数字、符号的文字不挂 UiLocalizedText");

            var cancel = root.transform.Find("SafeArea/Box/Cancel");
            var ok = root.transform.Find("SafeArea/Box/Ok");
            Check(cancel.GetComponent<Button>() != null && cancel.GetComponent<UiButtonSound>()?.Sound == "UiBack" && ok.GetComponent<UiButtonSound>().IsSilent,
                "按钮挂 UiButtonSound：关闭按钮默认 UiBack，none 是不出声");
            var cancelImage = cancel.GetComponent<Image>();
            float pillPpum = PillPpum(cancelImage.sprite, 64f);
            // border/PPU 负例：旧图 border 和是 49（ppum = 49 / 64）；新图的九宫格边不同，断言必须从切图推导、不能写死旧值。
            Check(!Mathf.Approximately(pillPpum, 49f / 64f) && cancelImage.sprite.border != Vector4.zero,
                $"border/PPU 负例：新图 border 和 {cancelImage.sprite.border.y + cancelImage.sprite.border.w}，ppum 不再是 49 / 64");
            Check(Mathf.Approximately(cancelImage.pixelsPerUnitMultiplier, pillPpum) && cancelImage.raycastTarget,
                $"Buttons/ 下的切图按药丸形设 pixelsPerUnitMultiplier = (九宫格上边 + 下边) × 100 / PPU / 高度（{pillPpum}），按钮接收点击");
            var look = cancel.GetComponent<UiButtonLook>();
            Check(look != null && look.GraySprite == AssetDatabase.LoadAssetAtPath<Sprite>("Assets/Textures/UI/Buttons/ButtonGrey.png") && look.GrayStyle == "ButtonGray"
                  && look.Label == cancel.Find("Label").GetComponent<UiTextStyle>() && ok.GetComponent<UiButtonLook>() == null,
                "按钮写了 graySprite、grayStyle 挂 UiButtonLook（灰底、灰样式、换样式的是按钮下的文字）；没写的不挂");
            var list = root.transform.Find("SafeArea/Box/List")?.GetComponent<UiRecycleList>();
            Check(list != null && list.Template.sizeDelta == new Vector2(480f, 40f) && list.Template.Find("Name") != null && !list.Template.gameObject.activeSelf,
                "列表：用滚动复用列表的建法，格子模板的大小和子节点");

            var so = new SerializedObject(root.GetComponent<ConfirmPopup>());
            Check(so.FindProperty("_okButton").objectReferenceValue == ok.GetComponent<Button>() &&
                  so.FindProperty("_title").objectReferenceValue == titleText, "按路径绑界面类的字段");
            Check(root.GetComponentsInChildren<Transform>(true).All(t => t.gameObject.layer == UiManager.UiRenderLayer), "所有节点在 UI 层");

            var again = Build(Spec());
            Check(again.Ok, $"没改过的能重新生成：{string.Join("；", again.Errors)}");
            var contents = PrefabUtility.LoadPrefabContents(path);
            contents.transform.Find("SafeArea/Box").name = "Renamed";
            PrefabUtility.SaveAsPrefabAsset(contents, path);
            PrefabUtility.UnloadPrefabContents(contents);
            var refused = Build(Spec());
            Check(!refused.Ok && refused.Errors.Any(e => e.Contains("不覆盖")) && AssetDatabase.LoadAssetAtPath<GameObject>(path).transform.Find("SafeArea/Renamed") != null,
                $"人改过的拒绝重新生成、文件不动：{string.Join("；", refused.Errors)}");
            var dry = Build(Spec("DryRun"), true);
            Check(dry.Ok && !File.Exists(Folder + "/DryRun.prefab"), "只查不写：不生成文件");

            var backdropSpec = Spec("Backdrop");
            backdropSpec["closeOnBackdrop"] = true;
            ((JObject)Node(backdropSpec, "Box/Cancel")).Remove("role");
            backdropSpec["fields"]["_cancelButton"] = UiPrefabBuilder.BackdropName;
            // 铺满 SafeArea 的装饰图（默认不挡，不然 Backdrop 被盖住）、伸出面板上边的图（点伸出去的部分会关，报告里提醒）
            ((JArray)backdropSpec["nodes"]).Insert(0, JObject.Parse("{\"name\":\"Glow\",\"type\":\"image\",\"sprite\":\"Panels/SlotGreen\",\"anchor\":\"stretch\"}"));
            ((JArray)Node(backdropSpec, "Box")["children"]).Add(JObject.Parse("{\"name\":\"Ribbon\",\"type\":\"image\",\"sprite\":\"Icons/IconCoin\",\"pos\":[0,262]}"));
            var backdropResult = Build(backdropSpec);
            var backdropRoot = AssetDatabase.LoadAssetAtPath<GameObject>(Folder + "/Backdrop.prefab");
            var backdrop = backdropRoot != null ? backdropRoot.transform.Find("SafeArea/" + UiPrefabBuilder.BackdropName) : null;
            Check(backdropResult.Ok && backdrop != null && backdrop.GetSiblingIndex() == 0 && backdrop.GetComponent<Button>() != null &&
                  backdrop.GetComponent<UiButtonSound>()?.Sound == "UiBack" && backdrop.GetComponent<Image>().color.a == 0f && backdropRoot.GetComponent<Button>() == null,
                $"点暗底关闭：SafeArea 下最底层铺满的透明按钮（在安全区里），根节点不是按钮{(backdropResult.Ok ? "" : "：" + string.Join("；", backdropResult.Errors))}");
            Check(backdropRoot != null && backdropRoot.transform.Find("SafeArea/Box").GetComponent<Image>().raycastTarget &&
                  !backdropRoot.transform.Find("SafeArea/Box/Coin").GetComponent<Image>().raycastTarget,
                "点暗底关闭：SafeArea 下第一层的图片（窗口本体）默认挡点击，点在里面不会落到 Backdrop 上；里面的图片照旧不接收点击");
            Check(backdropRoot != null && !backdropRoot.transform.Find("SafeArea/Glow").GetComponent<Image>().raycastTarget && backdropResult.Notes.Any(n => n.Contains("Glow 铺满")),
                "点暗底关闭：第一层铺满 SafeArea 的图片默认不挡点击（挡了就把 Backdrop 盖住），报告里提醒");
            Check(backdropResult.Notes.Any(n => n.Contains("Ribbon") && n.Contains("不在挡点击的范围里")) && !backdropResult.Notes.Any(n => n.Contains("Box/Coin") && n.Contains("不在挡点击")),
                $"点暗底关闭：伸出面板的图片报告里提醒（点伸出去的部分会关窗口），面板里面的不提醒：{string.Join("；", backdropResult.Notes.Where(n => n.StartsWith("提醒")))}");

            bool keptEdited = !UiPrefabBuilder.Delete(path, out string deleteProblem) && File.Exists(path);

            // 删的时候要从 Addressables 去掉并存盘：先手动放进框架的界面分组 UI_Common（拷走框架的项目里没有游戏的 UI 组）、存盘，删完看分组文件里还有没有它
            string backdropPath = Folder + "/Backdrop.prefab";
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            var group = settings.FindGroup(FrameworkUiGroup);
            string guid = AssetDatabase.AssetPathToGUID(backdropPath);
            string groupFile = AssetDatabase.GetAssetPath(group);
            settings.CreateOrMoveEntry(guid, group);
            AssetDatabase.SaveAssets();
            bool listed = File.ReadAllText(groupFile).Contains(guid);
            bool deleted = UiPrefabBuilder.Delete(backdropPath, out _) && !File.Exists(backdropPath);
            Check(keptEdited && deleted, $"删：人改过的不删（{deleteProblem}），没改过的删掉");
            Check(listed && settings.FindAssetEntry(guid) == null && !File.ReadAllText(groupFile).Contains(guid), "删：从 Addressables 分组里去掉，分组文件也存了盘");
        }

        /// <summary>失败注入：删文件失败、放进 Addressables 失败时不留半套，条目和记录能还原。</summary>
        static void Failures()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;

            // 删文件失败：Addressables 条目放回原分组、生成记录保留，再点一次还能删
            string path = Folder + "/DeleteFail.prefab";
            var built = Build(With(Spec("DeleteFail"), "group", FrameworkUiGroup), false, true);
            string guid = AssetDatabase.AssetPathToGUID(path);
            bool hadEntry = settings != null && settings.FindAssetEntry(guid) != null;
            string deleteProblem;
            try
            {
                UiPrefabBuilder.DeleteAssetHook = _ => false;
                bool deleted = UiPrefabBuilder.Delete(path, out deleteProblem);
                bool entryBack = settings != null && settings.FindAssetEntry(guid) != null;
                bool recorded = File.Exists(UiPrefabBuilder.RecordsPath) && File.ReadAllText(UiPrefabBuilder.RecordsPath).Contains(path);
                Check(built.Ok && !deleted && File.Exists(path) && entryBack && recorded &&
                      deleteProblem.Contains("生成记录保留") && deleteProblem.Contains("已放回原分组"),
                    $"删文件失败：预制体、生成记录都留着，Addressables 条目放回原分组 —— {deleteProblem}");
            }
            finally
            {
                UiPrefabBuilder.DeleteAssetHook = null;
            }
            Check(UiPrefabBuilder.Delete(path, out string retryProblem) && !File.Exists(path) &&
                  (settings == null || settings.FindAssetEntry(guid) == null),
                $"删文件失败后再删一次能删掉：{retryProblem}{(hadEntry ? "" : "（本来就没在 Addressables 里）")}");

            // 放进 Addressables 失败：生成到一半的预制体、条目、记录都清掉
            string failPath = Folder + "/AddressablesFail.prefab";
            UiPrefabBuilder.Result failed;
            try
            {
                UiPrefabBuilder.AddressablesProblemForTest = () => "注入的失败";
                failed = Build(With(Spec("AddressablesFail"), "group", FrameworkUiGroup), false, true);
            }
            finally
            {
                UiPrefabBuilder.AddressablesProblemForTest = null;
            }
            string failGuid = AssetDatabase.AssetPathToGUID(failPath);
            bool leftoverRecord = File.Exists(UiPrefabBuilder.RecordsPath) && File.ReadAllText(UiPrefabBuilder.RecordsPath).Contains(failPath);
            Check(!failed.Ok && failed.Errors.Any(e => e.Contains("放进 Addressables 失败") && e.Contains("注入的失败")) &&
                  !File.Exists(failPath) && !leftoverRecord &&
                  (settings == null || string.IsNullOrEmpty(failGuid) || settings.FindAssetEntry(failGuid) == null),
                $"放进 Addressables 失败：报出来、预制体/条目/记录都不留 —— {string.Join("；", failed.Errors)}");

            // 分组在检查后消失（FindGroup 返回 null）：报出来并清掉半套
            string missingGroupPath = Folder + "/MissingGroup.prefab";
            UiPrefabBuilder.Result missingGroup;
            try
            {
                UiPrefabBuilder.FindGroupForTest = _ => null;
                missingGroup = Build(With(Spec("MissingGroup"), "group", FrameworkUiGroup), false, true);
            }
            finally
            {
                UiPrefabBuilder.FindGroupForTest = null;
            }
            string missingGuid = AssetDatabase.AssetPathToGUID(missingGroupPath);
            bool missingRecord = File.Exists(UiPrefabBuilder.RecordsPath) && File.ReadAllText(UiPrefabBuilder.RecordsPath).Contains(missingGroupPath);
            Check(!missingGroup.Ok && missingGroup.Errors.Any(e => e.Contains("放进 Addressables 失败") && e.Contains("找不到分组")) &&
                  !File.Exists(missingGroupPath) && !missingRecord &&
                  (settings == null || string.IsNullOrEmpty(missingGuid) || settings.FindAssetEntry(missingGuid) == null),
                $"FindGroup 返回 null：报出来、预制体/条目/记录都不留 —— {string.Join("；", missingGroup.Errors)}");

            // AddToAddressables 变更体抛异常：走同一套清理
            string throwPath = Folder + "/AddressablesThrow.prefab";
            UiPrefabBuilder.Result thrown;
            try
            {
                UiPrefabBuilder.FindGroupForTest = _ => throw new InvalidOperationException("注入的取分组异常");
                thrown = Build(With(Spec("AddressablesThrow"), "group", FrameworkUiGroup), false, true);
            }
            finally
            {
                UiPrefabBuilder.FindGroupForTest = null;
            }
            string throwGuid = AssetDatabase.AssetPathToGUID(throwPath);
            bool throwRecord = File.Exists(UiPrefabBuilder.RecordsPath) && File.ReadAllText(UiPrefabBuilder.RecordsPath).Contains(throwPath);
            Check(!thrown.Ok && thrown.Errors.Any(e => e.Contains("放进 Addressables 失败") && e.Contains("注入的取分组异常")) &&
                  !File.Exists(throwPath) && !throwRecord &&
                  (settings == null || string.IsNullOrEmpty(throwGuid) || settings.FindAssetEntry(throwGuid) == null),
                $"放进 Addressables 变更体异常：报出来、预制体/条目/记录都不留 —— {string.Join("；", thrown.Errors)}");

            Check(!File.Exists(UiPrefabBuilder.RecordsPath + ".tmp"), "生成记录没有留下写了一半的 .tmp");
        }

        static void Errors()
        {
            Expect("描述里有没有的键", Mutate(s => s["colour"] = "red"), "读不出来", "colour");
            Expect("JSON 语法错", UiPrefabBuilder.BuildFromJson("{ 'name': ", new UiPrefabBuilder.Options { Addressables = false, Quiet = true }), "读不出来");
            Expect("节点类型不认识", Mutate(s => Node(s, "Box/Coin")["type"] = "picture"), "不认识");
            Expect("同一层重名", Mutate(s => ((JArray)Node(s, "Box")["children"]).Add(JObject.Parse("{\"name\":\"Coin\",\"type\":\"empty\",\"size\":[1,1]}"))), "两个叫 Coin");
            Expect("切图不存在", Mutate(s => Node(s, "Box/Coin")["sprite"] = "Icons/NoSuchIcon"), "不存在");
            Expect("切图没导入成 Sprite", Mutate(s => Node(s, "Box/Coin")["sprite"] = UiPrefabBuilder.AssetPrefix + NotSpriteFixture), "没导入成 Sprite");
            Expect("拉伸了却没设九宫格", Mutate(s => Node(s, "Box/Coin")["size"] = new JArray(80, 20)), "被拉伸了");
            Expect("没设九宫格的用 sliced", Mutate(s => Node(s, "Box/Coin")["imageType"] = "sliced"), "没设九宫格，不能用 sliced");
            Expect("样式名不存在", Mutate(s => Node(s, "Box/Title")["style"] = "NoSuchStyle"), "没有样式 NoSuchStyle");
            Expect("文本 key 不存在", Mutate(s => Node(s, "Box/Cancel/Label")["key"] = "Common.NoSuchKey"), "没有 key Common.NoSuchKey");
            Expect("有字母的文字没写 key", Mutate(s => Node(s, "Box/Count")["sample"] = "Gold 12"), "要写 key 或 keys");
            Expect("音效名不存在", Mutate(s => Node(s, "Box/Ok")["sound"] = "NoSuchSound"), "没有界面音效 NoSuchSound");
            Expect("界面类没有这个字段", Mutate(s => s["fields"]["_noSuchField"] = "Box/Ok"), "没有这个引用类型的序列化字段");
            Expect("界面类的字段没绑", Mutate(s => ((JObject)s["fields"]).Remove("_message")), "_message 没绑");
            Expect("字段绑的节点不存在", Mutate(s => s["fields"]["_okButton"] = "Box/NoSuchNode"), "没有节点 Box/NoSuchNode");
            Expect("字段的类型对不上", Mutate(s => s["fields"]["_okButton"] = "Box/Title"), "上没有 Button");
            Expect("按钮字段绑根节点", Mutate(s => s["fields"]["_okButton"] = ""), "根节点上没有 Button", "closeOnBackdrop");
            Expect("没有关闭按钮", Mutate(s => ((JObject)Node(s, "Box/Cancel")).Remove("role")), "没有关闭按钮");
            Expect("点暗底关闭但窗口本体不挡点击", Mutate(s =>
            {
                s["closeOnBackdrop"] = true;
                ((JObject)Node(s, "Box/Cancel")).Remove("role");
                s["fields"]["_cancelButton"] = UiPrefabBuilder.BackdropName;
                Node(s, "Box")["raycast"] = false;
            }), "没有挡点击的窗口本体");
            Expect("关闭按钮没绑到字段", Mutate(s =>
            {
                ((JObject)Node(s, "Box/Cancel")).Remove("role");
                ((JArray)Node(s, "Box")["children"]).Add(JObject.Parse("{\"name\":\"Close\",\"type\":\"button\",\"role\":\"close\",\"sprite\":\"Icons/IconCloseCircle\"}"));
            }), "没绑到界面类的字段上");
            Expect("界面类不存在", Mutate(s => s["panel"] = "NoSuchPanel"), "没有这个界面类");
            Expect("预制体名不对", Mutate(s => s["name"] = "bad name"), "首字母大写");
            Expect("组件类型不存在", Mutate(s => Node(s, "Box/Coin")["components"][0]["type"] = "NoSuchComponent"), "组件 NoSuchComponent 找不到");
            Expect("按钮灰的样式不在样式表里", Mutate(s => Node(s, "Box/Cancel")["grayStyle"] = "NoSuchStyle"), "grayStyle：样式表里没有样式 NoSuchStyle");
            Expect("按钮灰的底图不存在", Mutate(s => Node(s, "Box/Cancel")["graySprite"] = "Buttons/NoSuchButton"), "graySprite：");
            Expect("不是按钮却写了 graySprite", Mutate(s => Node(s, "Box/Coin")["graySprite"] = "Buttons/ButtonGrey"), "graySprite、grayStyle 只给按钮用");
            Expect("按钮下没有文字却写了 grayStyle", Mutate(s => ((JArray)Node(s, "Box")["children"]).Add(JObject.Parse(
                "{\"name\":\"Plain\",\"type\":\"button\",\"sprite\":\"Buttons/ButtonGreen\",\"size\":[200,64],\"grayStyle\":\"ButtonGray\"}"))), "按钮下没有文字");
            Expect("只横向拉伸的文字没写 size", Mutate(s => ((JArray)Node(s, "Box")["children"]).Add(JObject.Parse(
                "{\"name\":\"Strip\",\"type\":\"text\",\"anchor\":\"top-stretch\",\"style\":\"PopupBody\",\"fontSize\":20,\"sample\":\"1\"}"))), "Box/Strip：文字要写 size");
            Expect("列表写了 children", Mutate(s => Node(s, "Box/List")["children"] = JArray.Parse("[{\"name\":\"X\",\"type\":\"empty\",\"size\":[1,1]}]")), "列表不能写 children");
            Expect("格子模板写了 components", Mutate(s => Node(s, "Box/List")["item"]["components"] = JArray.Parse("[{\"type\":\"UnityEngine.UI.LayoutElement\"}]")),
                "格子模板不能写 components");
            Expect("格子模板的 size 只写了一个数", Mutate(s => Node(s, "Box/List")["item"]["size"] = new JArray(480)), "格子模板要写 size");
            Expect("字段绑格子里的节点", Mutate(s => s["fields"]["_message"] = "Box/List/Item/Name"), "不能绑格子里的节点");
            Expect("口子组件的值类型不对", Mutate(s => Node(s, "Box/Coin")["components"][0]["fields"]["m_MinWidth"] = "abc"), "LayoutElement.m_MinWidth：要写数");
            Expect("口子组件绑的节点不存在", Mutate(s => Node(s, "Box/Coin")["components"][1]["fields"]["m_Content"] = "Box/NoSuchNode"), "ScrollRect.m_Content：没有节点 Box/NoSuchNode");
            Expect("口子组件的资源里没有这个类型", Mutate(s => Node(s, "Box/Holder")["children"][0]["components"][0]["fields"]["m_Sprite"] = "asset:Assets/Fonts/UiTextStyles.asset"),
                "没有 Sprite 类型的资源");
            Expect("竖向拉伸的药丸形按钮没写 ppum", Mutate(s => Node(s, "Box/Ok")["anchor"] = new JArray(0.5, 0, 1, 0.2)), "要写 ppum");
            Expect("整屏的示例图写了 SafeArea", Mutate(s => s["mockup"] = JObject.Parse("{\"image\":\"Assets/Textures/UI/Icons/IconCoin.png\",\"node\":\"SafeArea\"}")),
                "整屏的示例图写 \"\"");
            Expect("点暗底关闭时铺满的图片挡点击", Mutate(s =>
            {
                s["closeOnBackdrop"] = true;
                ((JObject)Node(s, "Box/Cancel")).Remove("role");
                s["fields"]["_cancelButton"] = UiPrefabBuilder.BackdropName;
                ((JArray)s["nodes"]).Insert(0, JObject.Parse("{\"name\":\"Glow\",\"type\":\"image\",\"sprite\":\"Panels/SlotGreen\",\"anchor\":\"stretch\",\"raycast\":true}"));
            }), "整个盖住");
            var many = Mutate(s =>
            {
                Node(s, "Box/Coin")["sprite"] = "Icons/NoSuchIcon";
                Node(s, "Box/Title")["style"] = "NoSuchStyle";
                ((JObject)s["fields"]).Remove("_message");
            });
            Check(many.Errors.Count == 3, $"几处写错一次全报出来（3 处）：{string.Join("；", many.Errors)}");

            // 真的去生成（不是只查）：查描述时报的、生成时才查得出的，都不留下预制体和生成记录
            ExpectNothingWritten("查描述时报的（切图不存在）", Mutate(s => Node(s, "Box/Coin")["sprite"] = "Icons/NoSuchIcon", true), "不存在");
            ExpectNothingWritten("生成时才查得出的：引擎内置组件的字段名不对",
                Mutate(s => ((JArray)Node(s, "Box/Coin")["components"]).Add(JObject.Parse("{\"type\":\"UnityEngine.CanvasGroup\",\"fields\":{\"m_NoSuch\":1}}")), true), "没有这个序列化字段");
            ExpectNothingWritten("生成时才查得出的：加不上的组件（一个节点只能有一个图形组件）",
                Mutate(s => ((JArray)Node(s, "Box/Coin")["components"]).Add(JObject.Parse("{\"type\":\"UnityEngine.UI.RawImage\"}")), true), "加不上组件 RawImage");
            Check(!Directory.GetFiles(Folder, "*.prefab").Any(f => !f.EndsWith("Good.prefab")), "写错的都没生成文件");
        }

        /// <summary>测"分组、label 被人改过"用的 label：测试用的，已经在 Addressables 设置里。</summary>
        const string TestLabel = "Preload_Test";

        static void Addressables()
        {
            Expect("没写预加载", Build(Without(Spec("Addr"), "preload"), true, true), "没写预加载");
            Expect("预加载的 label 不存在", Build(With(Spec("Addr"), "preload", new JArray("Preload_NoSuchScene")), true, true), "Preload_NoSuchScene");
            Expect("分组不是界面的", Build(With(Spec("Addr"), "group", "Config"), true, true), "界面放 UI 组");
            var ok = Build(With(Spec("Addr"), "group", FrameworkUiGroup), true, true);
            Check(ok.Ok, $"分组、预加载对的只查不报：{string.Join("；", ok.Errors)}");

            // 真放进 Addressables（框架的界面分组 UI_Common；测完在 Run 的 finally 里去掉条目）
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            string path = Folder + "/Addr.prefab";
            var built = Build(With(Spec("Addr"), "group", FrameworkUiGroup), false, true);
            string guid = AssetDatabase.AssetPathToGUID(path);
            var entry = settings.FindAssetEntry(guid);
            string groupFile = AssetDatabase.GetAssetPath(settings.FindGroup(FrameworkUiGroup));
            Check(built.Ok && entry != null && entry.parentGroup.Name == FrameworkUiGroup && entry.address == "UI/Addr" && entry.labels.Count == 0 &&
                  File.ReadAllText(groupFile).Contains(guid), $"放进 Addressables：分组、key、label 对，分组文件存了盘{(built.Ok ? "" : "：" + string.Join("；", built.Errors))}");
            if (entry == null) return;

            entry.SetLabel(TestLabel, true, false, true);
            AssetDatabase.SaveAssets();
            var refused = Build(With(Spec("Addr"), "group", FrameworkUiGroup), false, true);
            Check(!refused.Ok && refused.Errors.Any(e => e.Contains("Groups 窗口改过")) && entry.labels.Contains(TestLabel),
                $"有人在 Groups 窗口加了 label：再生成拒绝、不冲掉：{string.Join("；", refused.Errors)}");
            var adopted = Build(With(With(Spec("Addr"), "group", FrameworkUiGroup), "preload", new JArray(TestLabel)), false, true);
            Check(adopted.Ok && entry.labels.Count == 1 && entry.labels.Contains(TestLabel), $"描述改成现在的样子就能再生成：{string.Join("；", adopted.Errors)}");

            UiPrefabBuilder.ForgetRecord(path);
            var lost = Build(With(Spec("Addr"), "group", FrameworkUiGroup), true, true);
            Check(!lost.Ok && lost.Errors.Any(e => e.Contains("生成记录丢了")), $"生成记录丢了：拒绝覆盖，原因里写上记录丢了：{string.Join("；", lost.Errors)}");
        }

        static UiPrefabBuilder.Result Mutate(Action<JObject> change, bool write = false)
        {
            var spec = Spec("Bad");
            change(spec);
            return Build(spec, !write);
        }

        static void ExpectNothingWritten(string name, UiPrefabBuilder.Result result, string contains)
        {
            string path = Folder + "/Bad.prefab";
            bool written = File.Exists(path) || File.Exists(UiPrefabBuilder.RecordsPath) && File.ReadAllText(UiPrefabBuilder.RecordsPath).Contains(path);
            Check(!result.Ok && result.Errors.Any(e => e.Contains(contains)) && !written,
                $"{name}：报出来、不留下预制体和生成记录{(written ? "（留下了）" : "")} —— {(result.Ok ? "没报" : string.Join("；", result.Errors))}");
        }

        static JObject With(JObject spec, string key, JToken value)
        {
            spec[key] = value;
            return spec;
        }

        static JObject Without(JObject spec, string key)
        {
            spec.Remove(key);
            return spec;
        }

        /// <summary>按路径找描述里的节点（相对 SafeArea）。</summary>
        static JToken Node(JObject spec, string path)
        {
            JToken nodes = spec["nodes"];
            JToken found = null;
            foreach (var part in path.Split('/'))
            {
                found = nodes.First(n => (string)n["name"] == part);
                nodes = found["children"];
            }
            return found;
        }

        static void Expect(string name, UiPrefabBuilder.Result result, params string[] contains)
        {
            bool ok = !result.Ok && result.Errors.Any(e => contains.All(e.Contains));
            Check(ok, $"{name}：{(result.Ok ? "没报" : string.Join("；", result.Errors))}");
        }

        static void Check(bool ok, string message)
        {
            if (ok)
            {
                _pass++;
                Debug.Log($"{Tag} PASS: {message}");
            }
            else
            {
                _fail++;
                Debug.LogError($"{Tag} FAIL: {message}");
            }
        }
    }
}
