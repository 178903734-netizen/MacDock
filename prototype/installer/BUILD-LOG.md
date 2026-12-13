# MacDock 打包日志

记录每次打安装包（`build-installer.ps1`）踩过的坑和必查项，避免下次重复犯错。
新条目**追加在最上面**，一条一个坑，按「症状 → 定位 → 根因 → 处理 → 以后怎么防」写，数据用实测值。

---

## 2026-12-11 · 复用被 `-SelfContained` 污染的中间产物，打出启动即崩的 9.3 MB 包

**症状**
`build-installer.ps1 -Version 1.0.3` 退出码 0，包也生成了，但体积只有 **9,801,330 字节（9.3 MB）**，
比历史包（11,012,722 ~ 10.5 MB）小了约 1.1 MB。装出来的程序启动即崩：
`0xC0000142`（DLL 初始化失败），事件日志 `Application Error 1000` 记 `coreclr.dll`、异常码 `0xc0000602`
（failfast，没有托管异常栈，`fly.log` 里只停在 `startup: main entered` 就没了）。

**定位过程（可复用的手法）**
1. 从旧包 `MacDock-Setup-1.0.2.exe` 里把内嵌的 `payload.zip` 抽出来（资源是连续字节，按 local header 走一遍即可解压），
   跑 `MacDockPrototype.exe --dcomp-test` → 退出码 0，说明旧包没问题、环境没问题。
2. 用旧 payload 当基准，只把本轮新产物的文件逐个替换进去重跑 `--dcomp-test`：**12 个依赖 DLL 里有 9 个单独替换就崩**，
   而新的 `MacDockPrototype.dll` 配旧依赖能正常跑 → 问题在依赖副本，不在本轮源码改动。
3. 对比文件体积即见异常（下面是坏 vs 好的实测值）：

   | 文件 | 坏包 | 正常 |
   |---|---|---|
   | System.Text.Json.dll | 651,264 | 1,585,152 |
   | Vortice.Direct2D1.dll | 548,864 | 1,323,008 |
   | SharpGen.Runtime.dll | 94,208 | 196,608 |
   | Vortice.D3DCompiler.dll | 36,864 | 61,440 |

**根因**
12-10 20:29 跑过一次自包含构建（`-SelfContained`，产出 `MacDock-Setup-1.0.3-full.exe`），把 `obj/`、`bin/` 里的
中间态和依赖解析改成了自包含那套。之后直接复用这些中间产物做框架依赖（默认）发布时，
`dotnet publish` 拷进 `installer/stage/app/` 的依赖是一套异常副本（体积小、加载即 failfast）。
脚本本身没问题：**清掉 `obj`、`bin`、`stage` 重跑，依赖体积和包体都回到历史量级，自检退出码 0。**

**处理**
```bash
cd prototype
rm -rf obj bin installer/stage          # 关键：连 stage 一起清
powershell -NoProfile -ExecutionPolicy Bypass -File installer/build-installer.ps1 -Version 1.0.3
```
产物：`installer/dist/MacDock-Setup-1.0.3.exe`，11,016,818 字节（10.5 MB），ProductVersion `1.0.3+<commit>`。

**以后怎么防**
- 跑过 `-SelfContained`（或任何改了 `--self-contained` / `-r` 的发布）之后，**下一包必须先清 `obj bin stage`**；
  平时增量打包也要先看体积是否落在预期区间。
- 体积是第一个报警信号：框架依赖包应该是 **约 10.5 MB**（自包含 `-full` 约 350 MB 量级）。掉到 9 MB 上下基本就是依赖拷错了。
- 别只看 `exit 0`：脚本退出码 0 只代表三个工程都编译封装成功，不代表产物能跑。
- 打完包抽查 payload 能跑（见下方清单第 3 步），比看日志靠谱。

---

## 打包后必查清单

```bash
cd /d/MacDock/prototype

# 1) 体积 + 时间戳：框架依赖包约 10.5 MB，且是刚才这次构建
powershell -NoProfile -Command "Get-Item 'installer\dist\MacDock-Setup-<ver>.exe' | Select-Object Length,LastWriteTime"

# 2) 依赖体积冒烟：这几个文件明显偏小就是依赖拷错了
ls -l installer/stage/app/System.Text.Json.dll installer/stage/app/Vortice.Direct2D1.dll
#   期望：System.Text.Json ~1,585,152；Vortice.Direct2D1 ~1,323,008

# 3) 让 payload 自己跑一遍（D3D11 + DirectComposition 全管线），**退出码必须 0**
powershell -NoProfile -Command "$p = Start-Process -FilePath 'installer\stage\app\MacDockPrototype.exe' -ArgumentList '--dcomp-test' -PassThru -Wait; 'exit=' + $p.ExitCode"

# 4) 本轮源码改动确实进包了：在包内 payload 的 MacDockPrototype.dll 里查本轮新增的字符串（.NET 字符串是 UTF-16）
python -c "d=open(r'installer/stage/app/MacDockPrototype.dll','rb').read(); print('FOUND' if '本轮新增的字符串'.encode('utf-16-le') in d else 'missing')"
```

补充约定：
- 版本号用 `-Version` 注入，不动 `version.txt`；本地打包版本固定 1.0.0，发布版本往上递增。
- 打包只出 `dist/` 产物，不发布：传 OSS / 改 `update.json` 由 `publish-update.ps1` 那一步单独做。
- 安装器崩溃主要在 `coreclr.dll` 里 failfast、无托管栈时，优先怀疑依赖副本 / 运行时版本，不要先去翻业务代码。
