using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Tests
{
    /// <summary>演示背包里的一个道具：图标、品质、数量。</summary>
    public readonly struct TestBackpackItem
    {
        public TestBackpackItem(int id, int icon, int quality, int count)
        {
            Id = id;
            Icon = icon;
            Quality = quality;
            Count = count;
        }

        public int Id { get; }
        public int Icon { get; }
        public int Quality { get; }
        public int Count { get; }
    }

    /// <summary>
    /// 演示背包里的格子：网格、列表、横向三种格子共用这个脚本，滚动时不分配内存。
    /// 没有的部件不填，比如只有列表的格子有名字。
    /// 显示用 TextMeshPro 带参数的 SetText，滚动时不分配内存。点击时用自己记下的序号（列表在 created 回调里挂一次点击）。
    /// </summary>
    public sealed class TestBackpackSlot : MonoBehaviour
    {
        [SerializeField] Image _background;
        [SerializeField] Image _icon;
        [SerializeField] TMP_Text _count;
        [SerializeField] TMP_Text _name;
        [SerializeField] GameObject _selected;
        [SerializeField] Button _button;

        /// <summary>现在显示的是第几项；回收后是 -1。</summary>
        public int Index { get; private set; } = -1;

        /// <summary>现在显示的道具编号。</summary>
        public int ItemId { get; private set; } = -1;

        /// <summary>被绑定过几次（测试用）。</summary>
        public int BindCount { get; private set; }

        public bool IsSelected => _selected != null && _selected.activeSelf;
        public Button Button => _button;

        /// <summary>格子刚建出来时调一次：挂点击。</summary>
        public void Init(Action<TestBackpackSlot> onClick) => _button.onClick.AddListener(() => onClick(this));

        public void Show(int index, in TestBackpackItem item, Sprite icon, Sprite background, bool selected)
        {
            Index = index;
            ItemId = item.Id;
            BindCount++;
            if (_icon.sprite != icon) _icon.sprite = icon;
            if (_background != null && _background.sprite != background) _background.sprite = background;
            _count.SetText("x{0}", item.Count);
            if (_name != null) _name.SetText("Item #{0}", item.Id);
            if (_selected.activeSelf != selected) _selected.SetActive(selected);
        }

        /// <summary>不再显示这一项（列表的 recycled 回调）。</summary>
        public void Clear() => Index = -1;
    }
}
