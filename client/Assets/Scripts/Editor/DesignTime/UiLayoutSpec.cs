using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 布局描述的格式和读法：一份 JSON 写着窗口里有哪些节点、各放在哪，交给生成界面用。
    /// docs/modules/ui-system.md 第 5 节。描述的是一个窗口预制体的节点树，看示例图写，交给 UiPrefabBuilder 生成预制体。
    /// 是一份 JSON，键名不分大小写；写了这里没有的键当错报出来（拼错的键不会被悄悄忽略）。预制体是源：描述只用在第一次生成和交付前的返工。
    /// </summary>
    public sealed class UiLayoutSpec
    {
        /// <summary>预制体名（首字母大写、只用字母和数字）：存成 Folder/Name.prefab，Addressables 的 key 是 UI/Name。</summary>
        public string Name;

        /// <summary>界面类：UiPanel 的子类，写全名或类名（类名在所有程序集里只有一个时）。要先写好、编译过。</summary>
        public string Panel;

        /// <summary>预制体放哪，默认 Assets/Prefabs/UI。</summary>
        public string Folder;

        /// <summary>Addressables 分组：UI 或 UI_ 开头的，要已经有。默认 UI。</summary>
        public string Group;

        /// <summary>预加载的 label（Preload_ 开头、要已经有），一定要写；打开时才下载的写空列表 []。</summary>
        public List<string> Preload;

        /// <summary>根节点的暗底（铺满、挡点击）。false = 透明，照样挡点击。默认 true。</summary>
        public bool Dim = true;

        /// <summary>
        /// 点暗底关闭：SafeArea 下最底层加一个铺满的透明按钮 Backdrop（能点的控件要在 SafeAreaFitter 里），算作关闭按钮，要绑到界面类的字段上（路径写 "Backdrop"）。
        /// 这时 SafeArea 下第一层的图片默认挡点击（窗口本体，点在里面不关）；一个挡点击的图片都没有时生成前报错。
        /// </summary>
        public bool CloseOnBackdrop;

        /// <summary>示例图（对图用）。</summary>
        public UiLayoutMockup Mockup;

        /// <summary>界面类的字段 → 节点路径（相对 SafeArea；根节点写 ""）、"asset:资源路径"，或者它们的数组。界面类里所有引用类型的序列化字段都要绑。</summary>
        public Dictionary<string, JToken> Fields;

        /// <summary>SafeArea 下的节点。</summary>
        public List<UiLayoutNode> Nodes;

        /// <summary>生成时不用、只给人看的说明（哪些值是估的、和示例图对不上的地方）。</summary>
        public List<string> Notes;
    }

    public sealed class UiLayoutMockup
    {
        /// <summary>示例图的路径（相对项目根目录），例如 ArtSource/Features/DailyReward/MockupDailyReward.png。</summary>
        public string Image;

        /// <summary>示例图对应的节点（相对 SafeArea 的路径）。单个面板的示例图写面板那个节点；整屏的示例图写 ""（按 SafeArea 的框对齐）。</summary>
        public string Node;
    }

    public sealed class UiLayoutNode
    {
        /// <summary>节点名：同一个父节点下不能重复。</summary>
        public string Name;

        /// <summary>image、text、button、empty、list。</summary>
        public string Type;

        /// <summary>锚点：预设名（center、top、bottom、left、right、top-left、top-right、bottom-left、bottom-right、stretch、top-stretch、bottom-stretch、
        /// middle-stretch、left-stretch、right-stretch、center-stretch）或 [minX, minY, maxX, maxY]。默认 center。</summary>
        public JToken Anchor;

        /// <summary>[x, y]：默认在锚点上（拉伸的方向取 0.5）。</summary>
        public float[] Pivot;

        /// <summary>[x, y]：anchoredPosition（相对锚点，y 向上为正）。默认 [0, 0]。</summary>
        public float[] Pos;

        /// <summary>[宽, 高]：sizeDelta（拉伸的方向上是比锚点框多出来的，负数是往里缩）。不写：拉伸的方向和锚点框一样大，没拉伸的方向用切图的原大小
        /// （没有切图的节点只在两个方向都拉伸时可以不写）。</summary>
        public float[] Size;

        // ---- image、button ----

        /// <summary>切图：Assets/Textures/UI/ 下的路径，不带扩展名，例如 Panels/PanelYellow。</summary>
        public string Sprite;

        /// <summary>simple、sliced。不写：切图设了九宫格就是 sliced。</summary>
        public string ImageType;

        public bool PreserveAspect;

        /// <summary>接收点击。图片默认 false（点暗底关闭的窗口，SafeArea 下第一层的图片默认 true），按钮总是 true。</summary>
        public bool? Raycast;

        /// <summary>颜色 #RRGGBB 或 #RRGGBBAA（一般不用：外观在切图里）。没有切图的按钮默认透明。</summary>
        public string Color;

        /// <summary>九宫格的 pixelsPerUnitMultiplier。默认 1；Buttons/ 下的切图默认 (九宫格的上边 + 下边) / 高度（药丸形按钮两端正好是半圆，docs/modules/ui-system.md 第 6 节），
        /// 竖向拉伸的药丸形按钮高度到运行时才知道，要自己写。</summary>
        public float? Ppum;

        // ---- button ----

        /// <summary>按钮音效（音效表里界面类的名字）："none" = 不出声。默认 UiClick，关闭按钮默认 UiBack。</summary>
        public string Sound;

        /// <summary>close = 关闭按钮（窗口至少要有一个，要绑到界面类的字段上）。</summary>
        public string Role;

        /// <summary>按钮灰的样子（写了就挂 UiButtonLook，界面代码设 Gray）：灰的时候的底图，Assets/Textures/UI/ 下不带扩展名的路径，例如 Buttons/ButtonGrey。</summary>
        public string GraySprite;

        /// <summary>按钮灰的时候文字的样式（样式表里的名字，例如 ButtonGray）；按钮下要有文字。</summary>
        public string GrayStyle;

        // ---- text ----

        /// <summary>固定文字：文本表的 key（挂 UiLocalizedText，来源是"文本表的 key"）。</summary>
        public string Key;

        /// <summary>代码设置的文字：代码可能显示的 key（挂 UiLocalizedText，来源是"由代码设置"）。</summary>
        public List<string> Keys;

        /// <summary>预制体里先放的字（代码设置的文字用；不写就用第一个 key 的预览语言文字）。只有数字、符号、没有 key 的文字也写在这里。</summary>
        public string Sample;

        /// <summary>文字样式（样式表里的名字）。</summary>
        public string Style;

        public float? FontSize;

        /// <summary>自动缩小：不写 = 开，下限是字号的 0.7；false = 关；[下限, 上限]。</summary>
        public JToken AutoSize;

        /// <summary>center（默认）、left、right、top、bottom、top-left、top-right、bottom-left、bottom-right。</summary>
        public string Align;

        public bool Wrap;

        /// <summary>overflow（默认）、truncate、ellipsis。</summary>
        public string Overflow;

        // ---- list ----

        /// <summary>滚动复用列表的方向：vertical（默认）、horizontal。</summary>
        public string Direction;

        /// <summary>列表的格子模板：只认 type（image 或 empty）、sprite、size（要写）、color、imageType、preserveAspect、raycast、ppum、children，名字固定是 Item。
        /// 格子由列表在运行时复制，格子里的节点不能绑到界面类的字段上。列表节点自己不能写 children。</summary>
        public UiLayoutNode Item;

        // ---- 都能用 ----

        /// <summary>描述写不了的组件：按类型名加组件、设字段（口子，少用）。</summary>
        public List<UiLayoutComponent> Components;

        public List<UiLayoutNode> Children;
    }

    public sealed class UiLayoutComponent
    {
        /// <summary>组件的类型：全名或类名。</summary>
        public string Type;

        /// <summary>字段 → 值：数字、true / false、字符串、枚举名、#颜色、[x, y]、节点路径或 "asset:资源路径"（按字段的类型取文件里的资源，PNG 给 Sprite 字段取的是 Sprite）。
        /// 字段用 SerializedObject 设；托管的组件生成前就查，引擎内置的组件生成时查。</summary>
        public Dictionary<string, JToken> Fields;
    }

    public static class UiLayoutSpecReader
    {
        static readonly JsonSerializerSettings Settings = new JsonSerializerSettings
        {
            MissingMemberHandling = MissingMemberHandling.Error,
        };

        /// <summary>读 JSON：语法错、写了没有的键时返回 null，error 里写明在哪。</summary>
        public static UiLayoutSpec Parse(string json, out string error)
        {
            error = null;
            try
            {
                var spec = JsonConvert.DeserializeObject<UiLayoutSpec>(json, Settings);
                if (spec == null) error = "描述是空的";
                return spec;
            }
            catch (JsonException e)
            {
                error = "描述读不出来：" + e.Message;
                return null;
            }
        }
    }
}
