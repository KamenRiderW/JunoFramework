#if UNITY_WEBGL && !UNITY_EDITOR && JUNOFRAMEWORK_MODULE_GAME_NET_TRANSPORT
using System;
using System.Runtime.InteropServices;

namespace JunoFramework.Game.Net.Transport
{
    /// <summary>
    /// WebGL 上用的 WebSocket 连接：直接用浏览器自带的 WebSocket。
    /// 经 Assets/Plugins/WebGL/JunoFrameworkSocket.jslib 调用。
    /// 收到的消息在 JS 那边排队，TryReceive 时取过来；不从 JS 回调 C#。浏览器只有一个线程，所有调用都在主线程。
    /// </summary>
    sealed class BrowserWebSocket : IWebSocket
    {
        [DllImport("__Internal")] static extern int JunoFrameworkSocket_Open(string url, int maxMessageBytes);
        [DllImport("__Internal")] static extern int JunoFrameworkSocket_State(int id);
        [DllImport("__Internal")] static extern string JunoFrameworkSocket_Error(int id);
        [DllImport("__Internal")] static extern int JunoFrameworkSocket_Send(int id, byte[] data, int length);
        [DllImport("__Internal")] static extern int JunoFrameworkSocket_NextLength(int id);
        [DllImport("__Internal")] static extern int JunoFrameworkSocket_Receive(int id, byte[] buffer, int length);
        [DllImport("__Internal")] static extern void JunoFrameworkSocket_Close(int id);
        [DllImport("__Internal")] static extern void JunoFrameworkSocket_Release(int id);

        static readonly byte[] Empty = new byte[1];

        int _id;

        public BrowserWebSocket(string url, int maxMessageBytes)
        {
            Url = url;
            _id = JunoFrameworkSocket_Open(url, maxMessageBytes);
        }

        public string Url { get; }

        public WebSocketState State => _id == 0 ? WebSocketState.Closed : (WebSocketState)JunoFrameworkSocket_State(_id);

        public string Error => _id == 0 ? null : JunoFrameworkSocket_Error(_id);

        public bool Send(byte[] message)
        {
            if (message == null) throw new ArgumentNullException(nameof(message));
            if (State != WebSocketState.Open) return false;
            return JunoFrameworkSocket_Send(_id, message.Length > 0 ? message : Empty, message.Length) != 0;
        }

        public bool TryReceive(out byte[] message)
        {
            message = null;
            if (_id == 0) return false;
            int length = JunoFrameworkSocket_NextLength(_id);
            if (length < 0) return false;
            message = new byte[length];
            JunoFrameworkSocket_Receive(_id, length > 0 ? message : Empty, length);
            return true;
        }

        public void Close()
        {
            if (_id != 0) JunoFrameworkSocket_Close(_id);
        }

        public void Dispose()
        {
            if (_id == 0) return;
            JunoFrameworkSocket_Release(_id);
            _id = 0;
        }
    }
}
#endif
