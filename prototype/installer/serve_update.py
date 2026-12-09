# 本地更新服务器：验证自动更新全链路（不依赖 OSS）
#
# 用途：把某个版本的安装包 + update.json 放到 http://127.0.0.1:8899 上，
#       然后用 MACDOCK_UPDATE_URL 环境变量把客户端指过来，就能完整走
#       「检测 → 下载 → 校验 → 安装」而不需要动真实 OSS。
#
# 用法：
#   python serve_update.py <目录>
#   目录里要有 update.json 和它引用的 setup.exe

import http.server
import socketserver
import sys
import os
import json

PORT = 8899


class Handler(http.server.SimpleHTTPRequestHandler):
    def __init__(self, *args, **kwargs):
        super().__init__(*args, directory=sys.argv[1] if len(sys.argv) > 1 else ".", **kwargs)

    def end_headers(self):
        # 清单必须不缓存，否则测的就不是真实行为
        if self.path.endswith("update.json"):
            self.send_header("Cache-Control", "no-store")
        super().end_headers()

    def log_message(self, fmt, *args):
        sys.stderr.write("[%s] %s\n" % (self.log_date_time_string(), fmt % args))


if __name__ == "__main__":
    os.chdir(sys.argv[1] if len(sys.argv) > 1 else ".")
    with socketserver.TCPServer(("127.0.0.1", PORT), Handler) as httpd:
        print(f"serving on http://127.0.0.1:{PORT}")
        httpd.serve_forever()
