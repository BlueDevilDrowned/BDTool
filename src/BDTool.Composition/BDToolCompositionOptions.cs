using BDTool.Core;

namespace BDTool.Composition;

/// <summary>
/// 组合根输入。所有可选值都有明确默认，调用方不需要了解内部实现。
/// </summary>
public sealed class BDToolCompositionOptions
{
    /// <summary>操作针对的项目路径；为空时使用当前工作目录。</summary>
    public string ProjectPath { get; init; } = string.Empty;

    /// <summary>操作目录文件路径；为空时使用输出目录下的 catalog/operations.json。</summary>
    public string? CatalogPath { get; init; }

    /// <summary>本机已安装的 BDTool MCP 程序集绝对路径；为空则项目配置写入端口不装配。</summary>
    public string? McpServerAssemblyPath { get; init; }

    /// <summary>应用版本，默认取 Core 中冻结的 BDTool 版本。</summary>
    public string AppVersion { get; init; } = BDToolIdentity.Version;

    /// <summary>
    /// 可选 unity-cli 可执行文件。为空时依次读取 BDTOOL_UNITY_CLI_PATH、
    /// 当前目录及祖先目录下的 .tools/unity-cli，最后只读 PATH 兜底。
    /// 显式给出但文件不存在时不静默回退，Editor Provider 保持未装配。
    /// </summary>
    public string? UnityCliPath { get; init; }

    /// <summary>
    /// 可选 Unity Editor 路径，供 unity-cli 启动编辑器时使用；为空时读取
    /// BDTOOL_UNITY_EDITOR_PATH / UNITY_EDITOR_PATH。只读取环境，不修改 PATH。
    /// </summary>
    public string? UnityEditorPath { get; init; }

    /// <summary>Editor 子进程默认超时；必须大于 0。</summary>
    public int EditorTimeoutMilliseconds { get; init; } = 60_000;

    /// <summary>
    /// 隔离 Prefab 审查绑定的工程根。与 RootPath、EditorPath、EditorSha256 必须同时配置；
    /// 四项全空时整体读取 BDTOOL_PREFAB_REVIEW_PROJECT/ROOT/EDITOR/EDITOR_SHA256，
    /// 选项与环境变量两组来源不混搭；任一组不完整时该能力保持关闭，不影响其他操作。
    /// </summary>
    public string? PrefabReviewProjectPath { get; init; }

    /// <summary>隔离 Prefab 审查使用的项目外私有根；必须与工程根互不包含。</summary>
    public string? PrefabReviewRootPath { get; init; }

    /// <summary>可信主机预置的 Unity Editor 绝对路径，不从业务请求选择。</summary>
    public string? PrefabReviewEditorPath { get; init; }

    /// <summary>可信主机预置的 Unity Editor 小写 SHA-256，启动前仍需重新核验。</summary>
    public string? PrefabReviewEditorSha256 { get; init; }

    /// <summary>可选统一数据根目录（对话、插件、模型配置与密钥）；为空时由 BDToolDataPaths 自动解析。</summary>
    public string? DataRoot { get; init; }

    /// <summary>
    /// Editor Provider 选择。默认 akio 保持 M2–M5 行为；official 使用
    /// Unity 官方 Pipeline HTTP 协议。未知值在组合阶段明确拒绝。
    /// </summary>
    public string EditorProvider { get; init; } = "akio";
}
