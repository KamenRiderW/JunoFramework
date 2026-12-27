// 网络层的 WebGL 部分：浏览器的 WebSocket，只收发二进制消息。
// 收到的消息在这里排队，C#（BrowserWebSocket）每帧来取，不从 JS 回调 C#。状态：0 连接中、1 已连上、2 正在关、3 已关（和 C# 的 WebSocketState 一致）。
// 错误只记第一条，自己调 Close 关掉的不算错。
var JunoFrameworkSocketLib = {
  $JunoFrameworkSockets: { next: 1, map: {} },

  JunoFrameworkSocket_Open: function (urlPtr, maxBytes) {
    var url = UTF8ToString(urlPtr);
    var id = JunoFrameworkSockets.next++;
    var s = { ws: null, state: 0, opened: false, queue: [], error: null, closeRequested: false, max: maxBytes };
    JunoFrameworkSockets.map[id] = s;
    var fail = function (message) {
      if (!s.closeRequested && s.error === null) s.error = message;
    };
    try {
      var ws = new WebSocket(url);
      ws.binaryType = 'arraybuffer';
      ws.onopen = function () {
        s.opened = true;
        if (s.state === 0) s.state = 1;
      };
      ws.onmessage = function (e) {
        if (s.state === 3 || s.error !== null) return; // 正在关时照样收（和 DotNetWebSocket 一样，收到关闭帧为止）
        if (!(e.data instanceof ArrayBuffer)) {
          fail('received a text message; only binary messages are expected');
          s.state = 2;
          ws.close(1003);
          return;
        }
        if (e.data.byteLength > s.max) {
          fail('message too large (' + e.data.byteLength + ' bytes, max ' + s.max + ')');
          s.state = 2;
          ws.close(1009);
          return;
        }
        s.queue.push(new Uint8Array(e.data));
      };
      ws.onclose = function (e) {
        s.state = 3;
        fail((s.opened ? 'closed by server' : 'connection failed') + ' (' + e.code + (e.reason ? ' ' + e.reason : '') + ')');
      };
      s.ws = ws;
    } catch (err) {
      s.state = 3;
      fail('connection failed: ' + err);
    }
    return id;
  },

  JunoFrameworkSocket_State: function (id) {
    var s = JunoFrameworkSockets.map[id];
    return s ? s.state : 3;
  },

  JunoFrameworkSocket_Error: function (id) {
    var s = JunoFrameworkSockets.map[id];
    if (!s || s.error === null) return 0;
    var size = lengthBytesUTF8(s.error) + 1;
    var buffer = _malloc(size);
    stringToUTF8(s.error, buffer, size);
    return buffer;
  },

  JunoFrameworkSocket_Send: function (id, ptr, length) {
    var s = JunoFrameworkSockets.map[id];
    if (!s || s.state !== 1) return 0;
    try {
      s.ws.send(HEAPU8.slice(ptr, ptr + length));
      return 1;
    } catch (err) {
      return 0;
    }
  },

  JunoFrameworkSocket_NextLength: function (id) {
    var s = JunoFrameworkSockets.map[id];
    return s && s.queue.length ? s.queue[0].length : -1;
  },

  JunoFrameworkSocket_Receive: function (id, ptr, length) {
    var s = JunoFrameworkSockets.map[id];
    if (!s || !s.queue.length) return -1;
    var message = s.queue.shift();
    if (length > 0) HEAPU8.set(message.subarray(0, length), ptr);
    return message.length;
  },

  JunoFrameworkSocket_Close: function (id) {
    var s = JunoFrameworkSockets.map[id];
    if (!s || s.state >= 2) return;
    s.closeRequested = true;
    s.state = 2;
    try {
      s.ws.close(1000);
    } catch (err) {
      s.state = 3;
    }
  },

  JunoFrameworkSocket_Release: function (id) {
    var s = JunoFrameworkSockets.map[id];
    if (!s) return;
    delete JunoFrameworkSockets.map[id];
    s.closeRequested = true;
    if (s.ws && s.state < 2) {
      try {
        s.ws.close(1000);
      } catch (err) {
        // 已经坏掉的连接，不用管
      }
    }
  }
};

autoAddDeps(JunoFrameworkSocketLib, '$JunoFrameworkSockets');
mergeInto(LibraryManager.library, JunoFrameworkSocketLib);
