# opencode-bdtool

为 **OpenCode V2 (`>=2.5.1`)** 打造的一组**完全解耦**的插件包集合（独立版本号、独立 RPC、独立 GUI 构建产物，可单独启用、更新或卸载）：

## 插件清单

| 插件包 | Plugin ID | 目录 | 职责 |
| :--- | :--- | :--- | :--- |
| `@bdtool/opencode-model-hub` | `bdtool-model-hub` | `packages/model-hub` | OpenCode 原生「设置」页内的多 Key 自定义模型池（支持 OpenAI-Compatible / OpenAI / Anthropic / Google、多 Key 轮询与 429/5xx 故障切换、一键拉取模型与连接测试、保存即热重载免重启） |
| `@bdtool/opencode-unity` | `bdtool-unity` | `packages/unity-workbench` | Unity 工程零配置接入（非 Unity 项目静默；Unity 项目自动挂载 `bdtool-mcp` 与领域技能，提供输入框上方状态胶囊与侧边编译诊断/测试/门禁面板，支持一键发给当前对话 AI 修复） |

## 构建与测试

在 `BDTool/plugins/opencode-bdtool` 目录下运行：

```bash
npm install
npm run typecheck
npm run build
npm run test
```

单独更新某一个插件（互不影响）：

```bash
npm --workspace=@bdtool/opencode-model-hub run build
npm --workspace=@bdtool/opencode-unity run build
```

## 接入 OpenCode V2

在全局 `~/.config/opencode/opencode.json`（或项目级 `opencode.json`）的 `plugins` 数组中分别引用需要的插件目录即可（热生效，无需重启 OpenCode）：

```jsonc
{
  "$schema": "https://opencode.ai/config.json",
  "plugins": [
    "E:/AI/BDTools/BDTool/plugins/opencode-bdtool/packages/model-hub",
    "E:/AI/BDTools/BDTool/plugins/opencode-bdtool/packages/unity-workbench"
  ]
}
```
