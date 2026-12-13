---
name: colony-management
description: 殖民地管理策略。在需要调整工作优先级、分配资源、规划发展时激活。
tags: ["生命/角色/心情", "生命/角色/需求", "概念/基础/指南"]
---

# 殖民地管理策略

## 工作优先级配置原则
- 每个殖民者专注 2-3 个核心技能，不要分散
- 灭火（Firefighter）优先级始终设为 1（全员）
- 就医（Patient）优先级设为 1
- 核心生产技能（烹饪、建造、锻造）优先级 1-2
- 辅助技能（搬运、清洁）优先级 3-4

`set_work_priority` 的 `work_type` 参数用工作类型 defName（核心 20 种）：

`Firefighter`, `Doctor`, `Patient`, `PatientBedRest`, `BasicWorker`,
`Warden`, `Handling`, `Cooking`, `Hunting`, `Construction`,
`Growing`, `Mining`, `PlantCutting`, `Smithing`, `Tailoring`,
`Art`, `Crafting`, `Hauling`, `Cleaning`, `Research`

DLC 工作类型只在对应 DLC 启用时可用：`Childcare`（生物技术）、`Fishing`（奥德赛）、`DarkStudy`（异常）。

注意：`Repair` 不是工作类型——修理属于 `Construction` 下的具体工作项，把 `Repair` 传给 `work_type` 会被跳过。

## 资源管理
储备目标按人口、季节和威胁等级动态调整，不套固定数字：
- 食物储备至少覆盖 5 天（人均每天约 2 份），稳定期 10~15 天；冬季或长期无法种植前，按消耗速度提前备足
- 医药通常每人 2~5 份；战斗频繁或远离贸易渠道时上调
- 零部件安全库存按设备数量、故障率和扩建计划估算，不固定为 10
- 钢铁优先留给电力、温控、生产设备和武器，不大规模用于普通围墙
- 白银按近期贸易计划保留（约 1000~3000），有明确采购目标时再定向积累
- 大规模采矿、扩建或招人前，先看 `get_game_context` 的有效财富拆解与 `get_defense_status` 的袭击规模推演，避免物品财富虚胖拉高袭击（详见 `[[wealth-and-raid-scaling]]`）

## 心情管理
- 保持平均心情 > 50%
- 关注心情低落的殖民者，优先解决需求
- 定期安排娱乐时间
- 优质食物和舒适的居住环境能显著提升心情

## 发展优先级
1. 食物供应稳定（种田、烹饪）
2. 基础防御设施（围墙、陷阱）
3. 研究工作台 + 电力供应
4. 关键科技解锁（电池、地热、精密装配）
5. 装备升级（武器、护甲）
6. 殖民地扩展（新房间、更多殖民者）

## 相关 Skill
- 财富与袭击规模 → [[wealth-and-raid-scaling]]
- 建造新房间 → [[base-building]]
- 装备分配 → [[equipment-optimization]]
- 资源采集与储藏 → [[resource-logistics]]
- 战斗部署 → [[combat-preparation]]
