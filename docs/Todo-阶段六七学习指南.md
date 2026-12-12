# Todo 后端学习指南 · 第六、七阶段

本文是后续实验设计。第五阶段结束时，四个进程已经能完成下单、扣库存、超时取消和库存释放。第六阶段学习怎样定位和发布这四个进程，第七阶段再增加网关、文件和视频能力。文中的新接口、表和部署资源均为建议设计。

先运行[前五阶段实验](../tests/README.md)，保留一笔成功订单和一笔失败订单的 ID。后面每一节都用可复现的故障检验设计。实验仅针对隔离环境。

## 第六阶段 · 让服务可诊断、可发布

### 6.1 从一个订单号找到整条调用链

**问题。** 用户说“下单后一直是 Pending”。[订单创建](../src/services/orders/Todo.Orders/OrderService.cs)已经提交，而 [OutboxDispatcher](../src/shared/Todo.Messaging/OutboxDispatcher.cs) 要等下一轮轮询才发布。HTTP 请求结束后，Worker 没有原请求的活动上下文。当前两个 Worker 有本地 Activity，CorrelationId 也能找到订单，但在 Tempo 中无法直接看到中间哪一步慢。

**为什么引入 Trace。** OrderId 串联业务数据，MessageId 识别一次事件及其重投，TraceId 帮助还原一次执行。保留三者，才能区分“同一事件重试了三次”和“订单创建了三次”。

**解决办法。**

1. 在隔离环境给四个进程都设置 `OpenTelemetry__ExportEnabled=true`，把 `OTEL_EXPORTER_OTLP_ENDPOINT` 指向可达的 Collector。当前[共享配置](../src/shared/Todo.Observability/ObservabilityBuilderExtensions.cs)会先检查导出开关。容器里的 localhost 指向容器自身。
2. 在两张 Outbox 表增加可空的 traceparent 和 tracestate。订单创建、库存结果、超时取消分别在写业务数据的同一事务中保存当时的上下文。只保留链路字段，排除 JWT、聊天原文和完整请求体。
3. Dispatcher 每条消息创建一个 Producer span，恢复已保存的上下文，把新的上下文注入 RabbitMQ Headers。Consumer 提取后为每次处理建立 Consumer span。库存结果沿用消费时的上下文重新写 Outbox。定时扫描如果没有上游上下文，就以新 Trace 开始，用订单号关联。跨批次或多个输入时使用 span link。
4. 为 Npgsql 接入数据库追踪，记录操作种类和耗时。用指标跟踪最老未发布消息的年龄、未发布数量、重试次数、死信数量、Pending 持续时间。单个订单 ID 留在日志和 Trace 中，避免指标维度随订单数量增长。

```mermaid
sequenceDiagram
    participant A as Orders API
    participant O as Order Worker
    participant Q as RabbitMQ
    participant I as Inventory Worker
    A->>A: 同事务保存订单、Outbox 和上下文
    Note over A,O: HTTP 已返回 201，等待轮询
    O->>Q: order.created + traceparent
    Q->>I: 提取消费上下文
    I->>I: Inbox、预留、结果 Outbox
    I->>Q: inventory.reserved + traceparent
    Q->>O: 消费结果并更新订单
```

**验收实验。** 暂停隔离环境的库存 Worker，创建一单，等待约十秒后恢复。能从创建请求进入订单发布、库存消费、结果发布和订单更新，并能区分数据库执行时间与排队时间。再把路由改成测试中的 unbound，确认能从日志定位 NO_ROUTE 和耗尽重试的行。

参考 [OpenTelemetry 消息追踪语义](https://opentelemetry.io/docs/specs/semconv/messaging/messaging-spans/) 和 [RabbitMQ 发布确认](https://www.rabbitmq.com/tutorials/tutorial-seven-dotnet)。

### 6.2 区分进程存活和业务就绪

**问题。** [Orders API](../src/services/orders/Todo.Orders.Api/Program.cs) 的 /healthz 固定返回 200。数据库不可用时，它仍然可能收到下单请求。反过来，如果把数据库连接放进存活探针，数据库故障会导致所有副本反复重启。

**为什么引入三类探针。** Kubernetes 对启动慢、暂时不能接流量和进程卡死的处理各不相同。探针的边界取决于失败后应该采取的动作。

| 信号 | 失败时的动作 | 建议检查 |
|---|---|---|
| startup | 等待启动，超过预算后重启 | 启动初始化是否完成 |
| liveness | 持续失败才重启容器 | 本进程能否响应，避免依赖外部服务 |
| readiness | 从 Service 可用后端移除 | 当前实例能否执行主要业务 |

**解决办法。** 两个 API 用 ASP.NET Core Health Checks 分组暴露 /health/live 和 /health/ready。订单 API 的下单依赖主库。RabbitMQ 短暂中断时仍可写 Outbox，所以先告警积压。主 API 对只影响聊天的 Redis 故障单独报告降级，避免让 Todo CRUD 一起下线。探测设置短超时，测量正常启动耗时后再设阈值。

Worker 没有 HTTP 入口。可以从记录最后一次成功轮询、消费订阅状态和进程存活开始，配合轻量健康端点或 exec 检查。**Worker 的 readiness 失败不会自动停止 RabbitMQ 投递。** 需要主动取消订阅或暂停消费，并保留未确认消息。空队列没有新消息也属于健康状态。

**验收实验。** 分别停止测试库、停止 Broker、模拟 Worker 轮询停滞。记录每个 Pod 的 Ready 状态、restart count、Outbox 最老消息年龄。只有进程失效才预期因 liveness 重启。

参考 [Kubernetes 探针](https://kubernetes.io/docs/concepts/configuration/liveness-readiness-startup-probes/)。

### 6.3 把 EF 迁移从服务启动移到发布流程

**问题。** 四个入口目前都调用 MigrateAsync。订单 API 和订单 Worker 共用一个上下文，扩容时多个进程重复参与迁移，迁移失败也会阻止启动。应用必须长期持有建表权限。

**为什么引入 Job。** 一次发布应该能独立回答“用了哪个版本的迁移、执行结果如何、失败后能否继续发布”。Job 还能单独持有 DDL 权限。

**解决办法。**

| 所属上下文 | 历史表 | 发布前执行者 |
|---|---|---|
| ApplicationIdentityDbContext | __EFMigrationsHistory_webapi | Web API 迁移 Job |
| OrderDbContext | __EFMigrationsHistory_orders | 订单迁移 Job，API 和 Worker 共用 |
| InventoryDbContext | __EFMigrationsHistory_inventory | 库存迁移 Job |

1. CI 从同一提交为三个上下文生成 EF migration bundle，审阅生成的 SQL 和预计锁表时间。把 bundle 与镜像版本一起存档。
2. 用带版本号的 Job 名称，每个上下文只启动一个任务，设定执行期限和有限重试。Job 通过 Secret 获取连接，避免把密码写进命令历史和日志。
3. 等待三个 Job 成功后再滚动更新四个 Deployment。确认流程可重复执行后，删除服务入口的启动迁移，应用账号仅保留业务所需权限。
4. 如果 Job 失败就停止发布，检查历史表与日志。回退镜像不会撤销数据库变更，涉及删除数据的变更要单独演练恢复。

**验收实验。** 在空测试库运行三份 bundle，再执行一次应没有待应用的变更。让其中一个 Job 使用没有建表权限的账号，确认旧版本继续服务，新版本没有开始发布。

参考 [EF Core 迁移部署](https://learn.microsoft.com/en-us/ef/core/managing-schemas/migrations/applying) 和 [Kubernetes Job](https://kubernetes.io/docs/concepts/workloads/controllers/job/)。

### 6.4 把验证和发布串成流水线

**问题。** 手工构建四个 dev 标签，很难知道某个 Pod 跑的是哪次提交，也容易只更新订单一侧的消息契约。

**为什么引入 CI/CD。** 让相同的代码、测试和镜像贯穿验证与发布，先在一个隔离环境练习。

**解决办法。** 每个 PR 先构建解决方案、运行 API 测试，再启动 [Compose 依赖](../tests/compose.yaml) 和跨服务测试。要求集成测试实际执行，全部跳过算失败。构建四个 Dockerfile，以提交 SHA 标记并记录镜像摘要。发布时依次运行迁移 Job、应用 Kustomize overlay、等待 rollout、执行真实登录和下单冒烟测试。保存变更前的镜像摘要。

**验收实验。** 故意让签名配置不一致，确认流水线在跨 API 登录测试处停止。再模拟错误镜像，验证可以定位失败版本并恢复上一个已验证镜像。

## 第七阶段 · 拓展业务边界

### 7.1 用 YARP 学习应用层网关

**问题。** [Traefik Ingress](../deploy/base/ingress.yaml) 已能将 /api/orders 与其余路径分开。若只需要路径分发，目前配置已经足够。多个客户端将来希望统一执行用户级限流、身份策略和请求追踪时，这些规则会分散到每个服务。

**为什么引入。** 学习把应用层策略集中到一个可测试的 .NET 入口，同时保留业务服务自己的资源授权。

**解决办法。** 先在本地将 YARP 作为可替换入口，只代理以下路由。保留原始路径和 Authorization，服务端仍执行 JWT 校验和 OwnerId 过滤。下单重试始终复用 ClientRequestId。

| 路由 | 目标 | 验证重点 |
|---|---|---|
| /api/Auth/register、/api/Auth/login | todo-api | 允许匿名，限制请求频率 |
| /api/orders/{**rest} | todo-orders | 201 的 Location 仍可通过网关读取 |
| /api/TodoItems、/api/todo-engagement 及子路径 | todo-api | 不改写业务 URL |
| /hubs/chat 及协商路径 | todo-api | 保留 WebSocket 升级和协商会话 |

尤其注意，若 Traefik 只把请求转给 YARP，原先直接指向 todo-api 的粘性配置就不能保证第二跳仍落在同一副本。先让聊天室继续走原入口，等第二跳的会话保持和断线重连测试通过后再切换。

**验收实验。** 对比直连与网关的错误码、延迟和跨用户隔离。用两个 API 副本同时测试 WebSocket 与 Long Polling。没有新增策略收益时可以继续使用现有 Ingress。

参考 [YARP 路由与集群配置](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/yarp/config-files?view=aspnetcore-10.0) 和 [SignalR 扩容要求](https://learn.microsoft.com/en-us/aspnet/core/signalr/scale?view=aspnetcore-10.0)。

### 7.2 大文件上传、续传和下载

**问题。** 上传大视频到一半断网，重新提交整个文件代价很高。让 API 缓冲完整文件也会占用大量内存和工作连接。

**为什么引入分片。** 原文件可以由对象存储接收，API 管理用户归属、进度和完成条件。先在本地验证 RustFS 对所需 S3 接口的支持。

**解决办法。**

1. POST /api/uploads 校验用户、文件大小和类型，生成不可猜测的对象名，保存 OwnerId、UploadId、预期大小和状态。客户端原始文件名只作展示。
2. API 为当前用户签发指定分片的短期上传地址。客户端限制并发，保存 PartNumber 和 ETag。中断后先查存储端已有分片，对照本地文件标识，只补传缺失部分。
3. POST /api/uploads/{id}/complete 核对用户、分片顺序、总大小和校验值，在对象存储完成合并。ETag 的含义取决于存储实现，独立校验文件内容。重复完成请求返回同一份文件记录。
4. 对象存储和 PostgreSQL 无法共享数据库事务。若合并已成功但数据库更新失败，重试时先查对象元数据，再补记 Completed 和 Outbox。只对已完成且归属正确的文件签发短期下载地址，验证 Range 下载。
5. 用户取消或会话过期时中止未完成的分片上传，回收临时空间。

**验收实验。** 上传五片，在第三片后中断客户端。恢复后只上传两片。重复完成得到同一文件，下载结果的 SHA-256 与原文件相同。另一个用户不能完成或下载该文件。

参考 [S3 Multipart Upload](https://docs.aws.amazon.com/AmazonS3/latest/userguide/mpuoverview.html)。

### 7.3 异步视频处理

**问题。** 视频转码耗时远长于普通 HTTP 请求。进程中途退出会留下半成品，重复消息可能重复转码。

**为什么引入独立 Worker。** 把 CPU、内存和临时磁盘消耗与 API 隔离。复用订单实验里已经验证过的消息确认、业务幂等和失败隔离。

**解决办法。** 先只处理一个样例视频，输出一个 MP4 和一张封面。上传完成时记录任务并写 Outbox。事件只携带文件 ID、版本、处理配置和任务 ID。以文件版本与配置建立唯一约束。Worker 领取任务，在受限的临时目录里调用 FFmpeg，限制并发、运行时间和输出大小。用参数列表传值，拒绝任意外部输入 URL。先写临时产物，校验可播放后才发布最终结果。任务重放时复用已完成的产物。

```text
Queued → Processing → Ready
              ↓
           Failed → 有限重试或人工检查
```

长时间转码时避免持有数据库事务。可以先把任务持久化后确认消息，再由 Worker 领取数据库里的任务。需要恢复崩溃后滞留的 Processing 任务。等基本流程跑通，再引入 HLS 分段和多码率。

**验收实验。** 在转码中途停止一次 Worker，恢复后只有一套可见产物。损坏的视频进入失败状态，用户能看到可理解的错误说明，其他任务可以继续处理。

参考 [FFmpeg 进度输出](https://ffmpeg.org/ffmpeg-all.html) 和 [HLS 输出格式](https://ffmpeg.org/ffmpeg-formats.html#hls-2)。

### 7.4 加做一次真实读写分离实验

**问题。** 当前本地读写连接默认指向同一数据库，不能观察复制延迟。换成异步副本后，刚创建的 Todo 可能暂时无法从读库读到。

**为什么引入。** 在可控延迟下区分最终一致性与必须读到最新结果的场景。

**解决办法。** 从一个主库、一个只读副本开始。列表读副本，创建响应直接返回已保存的数据。权限判断、库存条件更新和同一事务内的读取都使用主库。禁止把事务中的多个步骤拆到不同连接。记录复制延迟，再决定哪些接口要提供强一致读取。

**验收实验。** 在隔离环境暂停副本回放，创建 Todo 后立即读取列表，记录多久能查到。检查所有写操作仍只到达主库。

参考 [PostgreSQL Hot Standby](https://www.postgresql.org/docs/current/hot-standby.html)。
