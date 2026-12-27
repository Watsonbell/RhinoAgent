using RhinoAgent.Core.Config;

namespace RhinoAgent.Core.Agent;

/// <summary>
/// Built-in offline engineering recipes tailored for industrial design,
/// structural/geometric inspection, and Grasshopper parametric workflows.
/// </summary>
public static class DesignRecipes
{
    public static IReadOnlyList<DesignRecipe> BuiltIn { get; } =
    [
        new DesignRecipe(
            Id: "id-enclosure-draft",
            Category: "工业造型",
            Title: "圆角抽壳外壳 + 拔模质检",
            Description: "创建工业产品圆角外壳基体并抽壳，自动交由结构/几何质检做最小曲率半径与 Z 向拔模角分析。",
            Prompt: "先检查当前 Rhino 文档单位和图层；在新建图层 'Industrial::Housing' 上创建一个 120×70×30mm 的圆角外壳实体（圆角 R5，底部或顶面开口抽壳壁厚 2.5mm），随后交给结构/几何质检检查闭合性、体积、最小曲率半径与 [0,0,1] 拔模角/倒扣比例，并截取视口预览。",
            RecommendedMode: AgentExecutionMode.DesignAndVerifyPipeline),

        new DesignRecipe(
            Id: "gh-twisted-fins",
            Category: "参数化设计",
            Title: "GH 参数化扭转肋片表皮",
            Description: "离线检索 GH 真实组件并搭建带滑块控制的参数化扭转肋片结构，自动求解除错后预览。",
            Prompt: "请使用 Grasshopper 搭建一套参数化扭转肋片表皮结构：包含长度、宽度、高度、扭转角度、肋片数量等 Number Slider 参数，使用 Rhino 8 Python 3 脚本节点或原生组件批量连线生成；必须运行 gh_solve_and_inspect 确保零报错后再截取视口预览（先不要 Bake）。",
            RecommendedMode: AgentExecutionMode.MultiAgentHandoff),

        new DesignRecipe(
            Id: "gh-space-truss",
            Category: "结构参数化",
            Title: "GH 空间网架 / 桁架原型",
            Description: "创建双层参数化空间桁架（跨度、进深、高度、X/Y 分段、杆件半径可调）并自检报错。",
            Prompt: "在 Grasshopper 中新建文档，创建一个参数化双层空间桁架原型（含 SpanX、SpanY、Height、DivX、DivY、StrutRadius 滑块），优先用 gh_add_script_component(python3) 生成上下弦网格与腹杆并导出管体预览，调用 gh_solve_and_inspect 确认无报错后截取 Perspective 视口。",
            RecommendedMode: AgentExecutionMode.MultiAgentHandoff),

        new DesignRecipe(
            Id: "qa-mass-topology",
            Category: "几何质检",
            Title: "质量特性与拓扑完整性体检",
            Description: "分析选中物体的体积、表面积、质心、惯性矩、是否闭合实体及裸边/非流形边。",
            Prompt: "请检查当前 Rhino 中选中物体（若无选中则列出场景物体并选取主要实体）的体积、表面积、质心、主惯性矩、包围盒尺寸、IsSolid、裸边数量与非流形边数，给出结构与加工风险评估。",
            RecommendedMode: AgentExecutionMode.SingleAgent),

        new DesignRecipe(
            Id: "qa-clash-clearance",
            Category: "装配分析",
            Title: "双图层干涉碰撞与间隙检查",
            Description: "对比两个图层或两组零件之间是否存在布尔干涉碰撞，并估算最小装配间隙。",
            Prompt: "先列出当前 Rhino 的图层与物体；如果有两个及以上实体图层，选取主要装配组执行干涉碰撞体积与最小间隙检查（rhino_check_clearance_and_clash），并用简洁表格汇报结论。",
            RecommendedMode: AgentExecutionMode.SingleAgent)
    ];
}
