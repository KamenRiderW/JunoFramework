"""本地测试 WebGL 开发包用的静态服务器（第 11 项 B3）。

同一个端口同时提供页面（Builds/WebGL/Development）和远程内容（ServerData/WebGL），
页面和 bundle 同源，不需要 CORS（Addressables 的 Hosting Service 不带 CORS 响应头）。

- 端口默认 59338：开发 profile 的远程地址是 http://127.0.0.1:[HostingServicePort]，构建时写进 catalog，
  所以要用 Hosting Service 的端口，并且先停掉 Hosting Service。
- .br / .gz 文件带 Content-Encoding（Unity 的 Brotli / Gzip 压缩包不开解压回退时必须有）。
- 带 Last-Modified / ETag，条件请求没变时回 304（和 CDN 一样）：Unity 的 WebGL 加载器把 .data 和 .bundle
  存在浏览器缓存里，默认每次用前带 If-Modified-Since 来验证，回 304 才用缓存（BuildTools/UnityLoader/CachedFetch.js）。
  项目的 WebGL 模板（第 12 项）让文件名带内容 hash 的 bundle 缓存后直接用，日志里就不再出现它们的请求；
  .data 和不带 hash 的 bundle 仍是 304。
- 所有响应 Cache-Control: no-store：浏览器自己的 HTTP 缓存不参与，日志里的 304 都来自 Unity 加载器的缓存。
- --kbps：只对远程内容限速，模拟弱网看下载进度。
- 停掉这个进程 = 断网（页面已经加载完，之后的 catalog / bundle 请求连不上）。
- 只让远程内容断网、页面照常提供（第 12 项）：打开 /__offline（或启动时加 --offline），之后 catalog / bundle 请求
  直接断开连接、不回响应，和连不上服务器一样；/__online 恢复。冒烟测试每次启动只能跑一次，要刷新页面，
  用这个就能在"远程内容断网"时重新打开页面。

- --log：日志（和出错信息）写进这个文件而不是命令行窗口。Unity 菜单 JunoFramework/测包/启动资源服务器 在后台启动它时用
  （日志在 Library/JunoFramework/serve_webgl.log）。
- 只提供 --build、--data 两个目录里的文件：解析后不在目录里的（..、反斜杠、盘符）回 403。

用法（项目根目录）：python Tools/serve_webgl.py [--port 59338] [--build 目录] [--data 目录] [--kbps 200] [--offline] [--log 文件]
"""
import argparse
import datetime
import email.utils
import http.server
import os
import posixpath
import sys
import time
import urllib.parse

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

TYPES = {
    ".html": "text/html; charset=utf-8",
    ".js": "application/javascript",
    ".wasm": "application/wasm",
    ".data": "application/octet-stream",
    ".json": "application/json",
    ".hash": "text/plain",
    ".bundle": "application/octet-stream",
    ".css": "text/css",
    ".png": "image/png",
    ".ico": "image/x-icon",
    ".txt": "text/plain",
}
ENCODINGS = {".br": "br", ".gz": "gzip"}


def inside(file, folder):
    """file 解析后（含符号链接）在 folder 里面。"""
    folder = os.path.realpath(folder)
    return os.path.commonpath([os.path.realpath(file), folder]) == folder


def log(message):
    print(f"{datetime.datetime.now():%H:%M:%S.%f}"[:-3] + " " + message, flush=True)


class Handler(http.server.BaseHTTPRequestHandler):
    roots = []  # [(标签, 目录, 是否限速)]
    kbps = 0
    data_offline = False  # 远程内容断网：请求直接断开连接（/__offline、/__online 切换）

    def do_GET(self):
        self.serve(body=True)

    def do_HEAD(self):
        self.serve(body=False)

    def serve(self, body):
        path = urllib.parse.unquote(urllib.parse.urlsplit(self.path).path)
        path = posixpath.normpath(path).lstrip("/")
        if path in ("", "."):
            path = "index.html"
        if path.startswith("..") or "/../" in path or "\\" in path or ":" in path:
            return self.fail(403, path)  # Windows 上反斜杠也是分隔符、盘符会让 join 变成绝对路径
        if path in ("__offline", "__online"):
            Handler.data_offline = path == "__offline"
            log(f"remote content {'OFFLINE' if Handler.data_offline else 'online'}")
            return self.send_text(f"remote content {'offline' if Handler.data_offline else 'online'}\n", body)

        for tag, folder, throttled in self.roots:
            file = os.path.join(folder, *path.split("/"))
            if not inside(file, folder):
                return self.fail(403, path)
            if os.path.isfile(file):
                if tag == "data" and Handler.data_offline:
                    # 不回任何响应、直接断开：浏览器报网络错误，和连不上服务器一样。
                    self.close_connection = True
                    log(f"--- data {path} dropped (offline)")
                    return
                return self.send_file(file, path, tag, throttled and self.kbps > 0, body)
        self.fail(404, path)

    def send_text(self, text, body):
        data = text.encode("utf-8")
        self.send_response(200)
        self.send_header("Content-Type", "text/plain; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        if body:
            self.wfile.write(data)

    def send_file(self, file, path, tag, throttled, body):
        name, ext = os.path.splitext(file)
        encoding = ENCODINGS.get(ext)
        if encoding:
            ext = os.path.splitext(name)[1]
        stat = os.stat(file)
        size = stat.st_size
        last_modified = email.utils.formatdate(int(stat.st_mtime), usegmt=True)
        etag = f'"{size:x}-{int(stat.st_mtime):x}"'
        if self.headers.get("If-None-Match") == etag or self.headers.get("If-Modified-Since") == last_modified:
            self.send_response(304)
            self.send_header("Last-Modified", last_modified)
            self.send_header("ETag", etag)
            self.send_header("Cache-Control", "no-store")
            self.end_headers()
            log(f"304 {tag:4} {path}")
            return
        self.send_response(200)
        self.send_header("Content-Type", TYPES.get(ext.lower(), "application/octet-stream"))
        if encoding:
            self.send_header("Content-Encoding", encoding)
        self.send_header("Content-Length", str(size))
        self.send_header("Last-Modified", last_modified)
        self.send_header("ETag", etag)
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        started = time.monotonic()
        try:
            if body:
                with open(file, "rb") as f:
                    if throttled:
                        chunk = max(1024, self.kbps * 1024 // 10)
                        while data := f.read(chunk):
                            self.wfile.write(data)
                            time.sleep(0.1)
                    else:
                        self.wfile.write(f.read())
            log(f"200 {tag:4} {path} {size:,} B {time.monotonic() - started:.2f}s")
        except (ConnectionAbortedError, ConnectionResetError, BrokenPipeError):
            log(f"--- {tag:4} {path} aborted by client after {time.monotonic() - started:.2f}s")

    def fail(self, code, path):
        self.send_response(code)
        self.send_header("Content-Length", "0")
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        log(f"{code}      {path}")

    def log_message(self, *args):
        pass


def main():
    parser = argparse.ArgumentParser(description="本地测试 WebGL 开发包的静态服务器")
    parser.add_argument("--port", type=int, default=59338)
    parser.add_argument("--build", default=os.path.join(ROOT, "Builds", "WebGL", "Development"))
    parser.add_argument("--data", default=os.path.join(ROOT, "ServerData", "WebGL"))
    parser.add_argument("--kbps", type=int, default=0, help="远程内容限速（KB/s），0 = 不限")
    parser.add_argument("--offline", action="store_true", help="启动时远程内容就是断网状态（/__online 恢复）")
    parser.add_argument("--log", help="日志和出错信息写进这个文件（Unity 菜单在后台启动时用）")
    args = parser.parse_args()

    if args.log:
        os.makedirs(os.path.dirname(os.path.abspath(args.log)), exist_ok=True)
        sys.stdout = sys.stderr = open(args.log, "w", encoding="utf-8", buffering=1)

    for folder in (args.build, args.data):
        if not os.path.isdir(folder):
            sys.exit(f"目录不存在：{folder}")
    Handler.roots = [("page", args.build, False), ("data", args.data, True)]
    Handler.kbps = args.kbps
    Handler.data_offline = args.offline

    server = http.server.ThreadingHTTPServer(("127.0.0.1", args.port), Handler)
    log(f"serving http://127.0.0.1:{args.port}/  page={args.build}  data={args.data}  kbps={args.kbps or 'unlimited'}"
        f"{'  remote content OFFLINE' if args.offline else ''}")
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
