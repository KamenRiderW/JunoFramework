using UnityEngine;

namespace JunoFramework.Game
{
    /// <summary>
    /// 让物体一直转，Loading 画面里的占位模型用它。
    /// 用真实时间，暂停时也转。
    /// </summary>
    public sealed class LoadingSpinner : MonoBehaviour
    {
        [SerializeField] Vector3 _degreesPerSecond = new Vector3(0f, 60f, 0f);

        void Update() => transform.Rotate(_degreesPerSecond * Time.unscaledDeltaTime, Space.Self);
    }
}
