# TxViewer 3D

一个轻量的 Windows 三维查看器，用来直接打开 CATIA / Siemens 体系里的几何缓存文件，不需要装 CATIA、NX 或 Process Simulate。

拖文件进窗口就能看，主打一个"随手检查模型"——三角面数对不对、包围盒多大、零件树是不是完整。

## 支持的格式

| 扩展名 | 来源 | 解码方式 |
|---|---|---|
| `.cgr` / `.3drep` | CATIA V5 几何缓存 / 3D 表示 | CFV2 原生解码（`NativeCadReader`），失败时回退到宽容几何解码 |
| `.jt` | Siemens JT (Jupiter Tessellation) | 内置 `DLAT.JTReader` |
| `.jtmesh` | 本工具缓存的网格 | 直接读取 |
| `.3dxml` | CATIA 3DXML 包 | 从 zip 里取 CFV3 Skeleton 流（`Cfv3MeshReader`） |
| `.stp` / `.step` | STEP | 外部 `TxTools.StepReader.exe`（OpenCascade）三角化后读回 |
| `.stl` | 通用三角网格 | 内置解析 |
| `.obj` | 通用网格 | 内置解析 |

## 功能

**视图**
- 等轴测 / 前 / 上 / 右四个标准视图，`Alt+1~4`
- 适应窗口 `Ctrl+0`，自动旋转 `Alt+R`
- 线框叠加 `Alt+W`，包围盒显示 `Alt+B`
- 正交 / 透视切换 `Alt+O` / `Alt+T`
- 背景色四档：深空 / 石板灰 / 浅灰 / 白

**着色**
- 材质色（读文件里带的颜色，默认）
- 按部件着色（每个零件一个色，区分装配体最有用）
- 单色金属灰、法线着色

**模型信息**
- 左侧零件树，带复选框控制单个零件显隐，节点上标三角面数与顶点数
- 状态栏显示整体包围盒尺寸（mm）

**操作**
- 左键旋转 · 右键平移 · 滚轮缩放
- 文件拖放到窗口任意位置即可打开，`Ctrl+O` 打开对话框，`F5` 重新加载

## 运行要求

- Windows 10 1809+ / Windows 11，**x64**
- [.NET 8 桌面运行时](https://dotnet.microsoft.com/download/dotnet/8.0)（Desktop Runtime）
- [WebView2 运行时](https://developer.microsoft.com/microsoft-edge/webview2/)（Win11 自带；Win10 若缺需装 Evergreen Runtime）

三维渲染走 WebView2 里跑的 WebGL2 画布，所以 WebView2 是硬依赖，缺了会提示"无法初始化 3D 视图"。

## 下载

发行版在 [Releases](https://github.com/ShuiYinMaster/PDPS_TxViewer3D/releases) 页，最新的 `TxViewer3D_x.x_win-x64.zip` 解压双击 `TxViewer3D.exe` 即可，无需安装。

命令行带文件名可以直接打开：

```bat
TxViewer3D.exe "D:\model.cgr"
```

## 从源码构建

```bat
git clone https://github.com/ShuiYinMaster/PDPS_TxViewer3D.git
cd PDPS_TxViewer3D
dotnet build -c Release
```

发布框架依赖版：

```bat
dotnet publish -c Release -r win-x64 --self-contained false -o publish
```

STEP 支持依赖 `publish\Step\TxTools.StepReader.exe` 及其同目录原生 dll，缺了只影响 STEP，其它格式照常。

## 项目结构

```
TxViewer3D.csproj       .NET 8 WinForms 工程（WebView2 + SharpCompress）
MainForm.cs             主窗口：菜单、工具栏、零件树、WebView2 宿主、拖放
Program.cs              入口，带崩溃日志（%TEMP%\txviewer3d_crash.txt）
Assets/viewer.html      手写 WebGL2 渲染前端（无第三方 3D 库），与 C# 通过脚本调用通信
Core/
  MeshData.cs           网格 / 零件 / 场景模型
  Workspace.cs          临时工作区与缓存
Formats/
  ModelLoader.cs        按扩展名分发
  LegacyAdapters.cs     CGR / 3DXML / STEP 适配层
  CgrDecoder.cs         CGR 宽容几何解码
  JtMeshFile.cs         .jtmesh 读取
  StlObjDecoder.cs      STL / OBJ
  Legacy/               从 TxTools 迁过来的解码器（CFV2/CFV3/StepReader/原生缓存）
Jt/
  JtLoaderApi.cs        JT 读取封装
  JtDecoderSource*.cs   JT 9.x 适配
  Vendor/               上游 DLAT.JTReader 源码（MIT，见该目录 LICENSE）
prototype/              早期 Python + HTML 原型，仅作归档
```

## 实现说明

- **CGR 双路径**：优先走精确解码（保留原生语法），遇到带场景分支、需要矩阵展开的缓存会失败；此时自动回退到宽容几何解码并在状态栏给提示，保证"能看见形状"而不是直接报错。
- **3DXML**：解析 `Manifest.xml` 找根文档，按 `Reference3D` / `Instance3D` / `ReferenceRep` 构建产品结构树，再把每个 CFV3 几何流按实例矩阵摆到位。
- **STEP**：不开进程内 CAD 内核，直接调用 `TxTools.StepReader.exe` 做三角化，输出中间网格再读回，崩溃隔离在这个子进程里。
- **渲染**：C# 侧只负责解码和 UI，几何数据序列化后交给 `viewer.html` 里的 WebGL2 渲染器，视图操作通过 WebView2 的 `ExecuteScriptAsync` 反向调用。渲染器是自己写的（顶点缓冲 + 自定义 shader），没有引 three.js 之类的库，所以整个页面只有 30KB。

## 第三方组件与许可

| 组件 | 用途 | 许可 |
|---|---|---|
| [DLAT.JTReader](https://github.com/svr2kos2/JTReader) | JT 解析（`Jt/Vendor`） | MIT |
| [SharpCompress](https://github.com/adamhathcock/sharpcompress) | 压缩流解包 | MIT |
| [Microsoft.Web.WebView2](https://learn.microsoft.com/microsoft-edge/webview2/) | 渲染宿主 | Microsoft 专有（可再分发） |
| OpenCascade（`Step/` 内的 `TxTools.StepReader.exe`） | STEP 三角化 | LGPL（仅二进制引用，未修改） |

## 许可

本仓库代码采用 MIT 协议，见 [LICENSE](LICENSE)。

`Jt/Vendor` 目录为上游 MIT 代码，其版权归原作者所有，许可证见 [Jt/Vendor/LICENSE](Jt/Vendor/LICENSE)。
