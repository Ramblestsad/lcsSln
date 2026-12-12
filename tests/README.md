# Todo 后端实验 · 第一至五阶段

最快的学习路径是运行下面两组测试，再打开[真实认证测试](services/api/Todo.WebApi.Tests/AuthenticationTests.cs)和[跨服务测试](Todo.IntegrationTests/BackendTests.cs)，给对应的业务方法打断点。所有命令都从仓库根目录运行。

## 运行实验

第一组使用关系型内存 SQLite、TestServer 和现有的聊天替身。认证回归测试走实际登录与 JWT 校验。

```sh
dotnet build lcsSln.sln
dotnet test --project tests/services/api/Todo.WebApi.Tests/Todo.WebApi.Tests.csproj --no-build
```

第二组会实际连接 PostgreSQL、Redis 和 RabbitMQ。需要 Docker Compose，回环端口 35432、36379、25673 必须空闲。[Compose](compose.yaml) 的数据目录挂载在内存中，测试为每个场景创建独立数据库。停止容器会移除本次实验数据。

```sh
docker compose -f tests/compose.yaml up -d --wait
TODO_INTEGRATION=1 dotnet test --project tests/Todo.IntegrationTests/Todo.IntegrationTests.csproj --no-build
docker compose -f tests/compose.yaml down
```

未设置 TODO_INTEGRATION 时会跳过依赖容器的测试。运行第二组时应看到六个用例通过。模拟数据库超时、坏 JSON 和 NO_ROUTE 的错误日志来自预设故障，最终以测试断言为准。

## 一 · 登录和数据归属

打开 [TodoJwt](../src/shared/TodoJwt.cs) 和 [AuthEndpoints](../src/services/api/Todo.WebApi/Auth/AuthEndpoints.cs)。两个 API 编译同一份 JWT 设置，主 API 用 IdentityCore 存储账号，登录通过 SignInManager 检查密码和锁定状态。学习环境注册后即可登录，没有邮件确认流程。

| 操作 | 可以观察的结果 |
|---|---|
| 未登录请求 /api/TodoItems | 401，没有登录页跳转 |
| 登录后 POST /api/TodoItems | 提交 name、description、completed，服务端生成主键和 OwnerId |
| 另一用户 GET、PUT、DELETE 同一个资源 | 404，分页总数也只统计自己的任务 |
| POST /api/todo-engagement/checkin/claim | 无需请求体，UTC 每天 5 分。并发请求只有一次成功 |
| GET /api/todo-engagement/checkin/summary?year=2026&month=12 | 一次读取整月 Bitmap，按高位优先解析日期 |
| POST /api/todo-engagement/apply/{id}/stock | 仅所有者可以设置剩余名额，正文为 `{"stock":1}` |
| POST /api/todo-engagement/apply/{id}/claim | 所有者开放名额后，其他已登录用户可凭任务 ID 报名。重复报名返回 409，无法读取私人任务正文 |

PUT 使用路径 ID。热度按用户隔离，热榜只有连续七天无访问时才整体过期。它没有计算滚动七日访问量。

## 二 · 消息何时可以确认

打开 [OutboxDispatcher](../src/shared/Todo.Messaging/OutboxDispatcher.cs) 和 [MessageConsumer](../src/shared/Todo.Messaging/MessageConsumer.cs)。在发布后的 UPDATE 和消费后的 ACK 各打一个断点。

- 并发启动时，如果声明队列收到临时的 404，Worker 会在新通道上有限重试。发布端一次领取最多 20 条，整批取满就继续领取。确认和路由检查通过后才写 PublishedOnUtc。每次发布等待最多 10 秒。
- 发布失败使用 LockedUntilUtc 延迟重试，默认首次尝试加 5 次重试。超过上限后行仍保留，需排查原因再决定是否重发。领取后进程退出，未完成行的租约在 5 分钟后到期。
- 消费端用新的依赖注入作用域重试临时错误。无效消息或重试耗尽会先确认发布到原队列名加 `.dead` 的持久队列，再确认原消息。这里的消费重试计数只覆盖本次投递，进程重启后的重新投递会重新计数。每次处理一个消息，等待重试时该消费者也会等待。
- 数据库已经提交但 ACK 丢失时，重复投递由 Inbox 唯一键拦截。这个过程允许重复投递。

以下只读 SQL 可在实验库中定位没有成功发布的订单事件。库存端对应表是 inventory_outbox_messages。

```sql
SELECT "MessageId", "CorrelationId", "EventType", "RetryCount", "LastError", "LockedUntilUtc"
FROM order_outbox_messages
WHERE "PublishedOnUtc" IS NULL
ORDER BY "Id";
```

## 三 · 哪些代码值得共享

[Todo.Messaging](../src/shared/Todo.Messaging) 负责连接、拓扑、发布和投递。两个 Worker 各自决定如何处理业务、哪些数据需要在一个事务内提交。顺着 [InventoryHandler](../src/services/inventory/Todo.Inventory.Worker/Services/InventoryHandler.cs) 看一次扣减，再看 [InventoryResultHandler](../src/services/orders/Todo.Order.Worker/Services/InventoryResultHandler.cs) 如何更新订单。

在 OrdersAreIdempotentAndBoundedByStock 中观察成功、库存不足、重复投递和无法路由的消息。在 ConcurrentReservationsCannotOversell 中，八个并发请求争抢 100 件库存，每次 30 件，预期三个成功，剩余 10 件。

## 四 · HTTP 幂等与超时补偿

用下面的请求体向 `POST /api/orders` 提交一笔示例订单。

```json
{
  "clientRequestId": "416356b0-3a79-424c-8e32-8aa09aa29ed6",
  "sku": "DEMO",
  "quantity": 3
}
```

新库预置 DEMO 库存 100 件。相同用户重试同一请求时复用 clientRequestId，会得到相同的 201 创建回执。改数量却复用同一 ID 会得到 409。查看当前状态要 GET 返回的 Location。跨用户相同 ID 表示独立的请求。未知 SKU 走库存失败流程。

[OrderTimeoutWorker](../src/services/orders/Todo.Order.Worker/Services/OrderTimeoutWorker.cs) 每 5 秒领取最多 100 条过期 Pending 订单。结果消费者也检查创建后 15 分钟的截止时间。两者锁定同一订单行，终态不会被迟到结果覆盖。

| 事件顺序 | 库存处理 |
|---|---|
| 先预留，再超时取消 | 根据预留表归还库存，并将预留数量清零 |
| 先取消，再收到创建 | 先插入零数量记录，之后无法为同一订单再次预留 |
| 重复收到相同消息 | Inbox 阻止重复处理 |

TimeoutReleasesStockExactlyOnce 直接创建已过期订单来测试两种顺序，不需要等待 15 分钟。数据库轮询适合本实验，优点是时间和状态可在同一库查询。延迟队列可以减少空闲扫描，但仍需处理延迟消息重复和订单已完成。时间轮适合大量短定时器，需要额外设计重启恢复和多实例分工。

## 五 · 两个进程怎样共享聊天室

打开 [ChatRoomRedisService](../src/services/api/Todo.WebApi/Chat/ChatRoomRedisService.cs)。加入和离开分别用一段 Lua 更新连接所属房间、用户连接计数和成员集合。脚本返回 0 表示无变化，1 表示只改变连接数量，2 表示成员首次上线或最后一次离线。消息写入与历史截断也在同一脚本内完成。

TwoHostsShareChatAndAtomicEngagement 创建两个独立 TestServer，使用同一 JWT 登录两个连接。它们只能借助 Redis backplane 跨宿主广播。先退出一端时成员仍存在，退出最后一端才移除成员。这个实验使用 Long Polling，直接指定各自宿主。

要验证真实入口，在[本地部署](../deploy/README.md)中将 todo-api 扩到两份，使用允许 Cookie 的客户端经过 Traefik 连接 /hubs/chat。观察协商响应的 todo_affinity 和后续请求的 Cookie。用两个独立客户端确认它们落在不同 Pod 后再进行广播，分别查看两个 Pod 的连接日志。Redis 负责跨实例广播，粘性 Cookie 负责同一连接的连续请求。参考 [SignalR 扩容说明](https://learn.microsoft.com/en-us/aspnet/core/signalr/scale?view=aspnetcore-10.0)。

硬终止 Pod 时不保证执行断开回调，Redis 可能留有过期在线成员。当前没有心跳租约和后台清理器。实验使用单节点 Redis，多键 Lua 还未针对 Redis Cluster 做分槽设计。

## 手工启动本地服务

本次更新采用新的 EF 初始基线，开发配置默认使用空库 `todo_lab`。保留原有 `axes`，不要让覆盖配置指回旧库。先准备 PostgreSQL、Redis、RabbitMQ，按实际环境覆盖连接参数。独立实验建议使用隔离的 Redis 和 RabbitMQ 虚拟主机，避免混入其他环境的事件。

在同一终端设置一次签名密钥，两份 API 必须继承同一个值。下面的命令从同一 shell 启动四个进程，先启动主 API 初始化空库，首次启动等主 API 就绪再启动其余进程。

```sh
export Jwt__Key="$(openssl rand -hex 32)"
dotnet run --project src/services/api/Todo.WebApi --launch-profile Local &
# 等主 API 就绪后继续
dotnet run --project src/services/orders/Todo.Orders.Api --launch-profile Local &
dotnet run --project src/services/orders/Todo.Order.Worker --launch-profile Local &
dotnet run --project src/services/inventory/Todo.Inventory.Worker --launch-profile Local
```

主 API 使用 http://localhost:5173，订单 API 使用 http://localhost:5180。每次更换签名密钥需要重新登录。集成测试自行生成密钥，使用独立容器，无需手工启动这四个进程。
