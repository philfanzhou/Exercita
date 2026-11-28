# ADR-003：Exercita 服务目标态为 WebAPI-Only（冻结决策）

## 状态

已实施（Implemented） — 2026-07-10 接受，2026-07-12 迁移完成（gRPC 已下线）

## 背景

作出该决策时，Exercita 的前身 `ruoyu.homework` 采用 **WebAPI/gRPC 混合态**：
- Normal 作业（9 个 RPC：Create/Get/Update/Delete/Submit/Review/LogProcess/GetProcessHistory/GetList）通过 gRPC 主机（端口 5008，`HomeworkGrpcServiceBase`）+ gRPC `HomeworkServiceImpl`。
- ADR-002 新 PeriodicCheckIn 功能（打卡 = 5 个 HTTP 端点，端口 5009）已实现纯 HTTP。
- 教师指派 N 天打卡任务 / 学生每日上传图片 场景（即"连续10天背单词"）是 Normal + PeriodicCheckIn 两类作业的 HTTP 承载主体。

此前"目标态"未在文档中冻结，实现 agent 无法分辨"gRPC 是否还能新增端点"。ADR-002 未显式声明协议约束，仅 PeriodicCheckIn 默认走了 HTTP — 这是隐性的路径选择，不是 explicit policy。

## 决策

**Exercita 服务的目标态是 WebAPI-Only。全部 14 个 API 端点通过 HTTP 暴露（9 个 Normal HTTP + 5 个 PeriodicCheckIn HTTP）。**

### 硬约束（实现 agent 必须遵守）

| # | 约束 |
|---|------|
| C1 | **Worker Agent 不得新增grpc端点**（禁止修改 `.proto` 新增 RPC 签名；禁止在 `Program.cs` 新增 `MapGrpcService<>()` 调用）。|
| C2 | **所有新 API 仅通过 HTTP 端点暴露**（`NormalHttpEndpoints.cs` + `PeriodicCheckInEndpoints.cs`）。|
| C3 | **Normal 9 个存量 gRPC RPC 实现 1:1 HTTP 迁移**（迁移路径 = proto 消息 → JSON DTO，方法签名对应 02-SPEC §1.2）。|
| C4 | **评分 / 幂等 / 错误码逻辑保留在 `HomeworkDomainService`**（gRPC `HomeworkServiceImpl` 内的业务代码搬迁到 DomainService，服务层 HTTP endpoint 调 DomainService）。|
| C5 | **迁移完成前** gRPC `HomeworkServiceImpl` + port 5008 保留不动、不扩，保证存量调用零回归；`HomeworkServiceImplTests` 不删除。✅ 迁移窗口期已结束（2026-07-12）。|
| C6 | **迁移完成后**：`AddGrpc()` / `MapGrpcService<>()` 调用移除；`homework.proto` 删除；端口 5008 下线。✅ 已于 2026-07-12 执行。|
| C7 | **PeriodicCheckIn 已是 HTTP**，本 ADR 不重写其实现，仅补全文档使其与 Normal HTTP 在编码/错误/测试约定层对齐。|

### 范围

| 维度 | 迁移前 | 目标态（已达成） |
|------|------|--------|
| 新业务功能（PeriodicCheckIn + 所有未来功能）| ✅ HTTP | ✅ HTTP |
| 存量 Normal 作业 RPC（9 个）| gRPC | ✅ 已迁移到 HTTP（`NormalHttpEndpoints.cs`）|
| 端口 5008（gRPC）| 在线 | ✅ 已下线 |
| 端口 5009（HTTP）| 在线 | ✅ 唯一端口 |

### 动机

- 协议收敛：Exercita、doclibrary（现已迁出为独立仓库 Doctheca，ADR-0012）、questionBank（现已迁出为独立仓库 Quaestura，ADR-0011）最终统一 HTTP；仅 student / mistake 保留 gRPC（investigation 阶段保留）。
- 运维简化：双协议增加 tracing、证书、LB 配置成本。HTTP 一致性降低跨服务调试成本。
- 新同学 onboarding：不再需要同时理解 gRPC proto + REST 控制器两套范式。
- 对齐 ADR-002：PeriodicCheckIn 默认走了 HTTP — 把隐性选择升级为显性 policy。

### 不在本次范围内（需单独 task）

- 迁移 9 个存量 gRPC RPC 到 HTTP 的具体方案（路由 / 协议 / proto 删除 / consuming side 解耦 / 客户端库 cleanup）。
- gRPC 端口下线步骤。
- 整体项目 gRPC 保留决策（investigation 后可能对学生/错题服务做同样迁移）。
- 重写现有 `HomeworkServiceImplTests` 的 gRPC 测试为 HTTP 测试。

## 文档更新清单

为了确保"目标态"在文档中可查、可 gate-check，以下文档按本 ADR 更新：

| 文档 | 更新内容 |
|------|---------|
| `docs/modules/Homework/03-DESIGN.md` §15 "复用 gRPC 主机" | 改为："复用 homework 基础设施（DB + 仓储 + HTTP 端点），gRPC 主机已下线" |
| `docs/modules/Homework/03-DESIGN.md` §79-80 架构树 | 移除 `HomeworkServiceImpl.cs` 条目（gRPC 实现已删除） |
| `docs/development/Deployment.md` 端口表 | 移除 5008 端口；仅保留 5009 HTTP |
| `docs/development/ErrorHandling.md` 章节 | 移除 gRPC 状态码章节（gRPC 已下线） |
| `docs/development/Testing.md` 章节 | 移除 gRPC 测试章节；保留 `NormalHttpEndpointsTests` |

## 约束

- **新 API（含 PeriodicCheckIn 新增端点 / 未来 PrintThenSubmit）必须 HTTP。**
- `Program.cs` 不得新增 `MapGrpcService<>()` 调用。
- `homework.proto` 不得新增 RPC 定义。
- `.proto` 文件保留至迁移完成。
- 现有 gRPC 实现类在迁移窗口期**可读可测但不可扩**。后果

### 正向

- 协议决策实现 agent 可校验：grep 新端点是否出现在 HTTP Endpoints/、而非 gRPC Service 实现。
- 新同学不再困惑"什么时候用 gRPC / 什么时候用 HTTP"。
- 为最终删除 gRPC 主机铺路。

### 风险

| 风险 | 缓解 |
|------|------|
| 迁移窗口期内同时维护 HTTP + gRPC 两践行 | 当前已是混合态，ADR-002 已落地 HTTP 新能力；本 ADR 只收敛方向，不增负担 |
| consuming side 引用 `homework.Client`（gRPC 生成的客户端）可能在迁移期断裂 | 独立 task 迁移时梳理消费方；本 ADR 不涉及代码改动 |
| 文档与代码短期不一致 | 文档明确标注"deprecated + migration window"，代码保留 gRPC 实现 |

## 参考

- ADR-002（PeriodicCheckIn 类型设计）
- `docs/modules/Homework/03-DESIGN.md §15`
- `docs/development/Deployment.md §端口表`
- 现有 gRPC 实现：`src/Contract/Protos/homework.proto` + `src/Service/HomeworkServiceImpl.cs`
