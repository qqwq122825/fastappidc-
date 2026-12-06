# v2026.12.6.12 卡顿采样（待 Windows 实机验证）

本次只合并到安全副本；原项目、原成品、账号/设备数据与配置未改。
既有 MODIFIED_FILE.zip 与 PERFORMANCE_PARENT.tar.gz 内源码逐文件与当前主项目一致，无额外采样实现可合并。

## 使用

重新构建副本的 Windows 程序后，左侧“卡顿采样（约10秒）”可在任务运行、停止中或后台失联时点击。
采集10点，通常约9—10秒；后台超时每点最多1.5秒，总时长可能接近15秒。
输出在 EXE 旁 data/diagnostics/stall-*.jsonl，逐点落盘，最后一行 summary。
与调试开关无关，不暂停、不重启任务、不修改验证分类与重试策略。

## 如何看

- UiHeartbeatDelayed：界面心跳超过2秒，可能是 UI 线程阻塞；需要界面恢复后读取报告。
- BackendTimeout / BackendHttpFailure：独立后台请求超时/失败；不能据此断言业务死锁。
- FileApiGateHeld：文件接口串行门闩持有超过2秒；观察等待数与持有时间，导出/启动等正常慢操作也可能触发。
- WorkspaceLockBusy：快照读锁忙，采样立即返回，不等待该锁，不读取磁盘或数据库。
- OrderedCommitBacklog：连续两秒没有提交进度且有已完成结果积压，检查前序行请求、结果写入和数据库。
- ActiveRequest/GSA/init、GSA/complete、公共头/get_headers、设备注册/...：对应请求仍在执行，OldestMs是最早未完成请求的时长，不是已证实根因。
- ProxyPoolUnavailable / DevicePreparationWait / NoAdmittedRows：代理、设备准备或尚无读入行的线索；暂停和停止不作此判断。
- RequestsTurningOver：采样间请求结束数仍在增长，哪怕并发数相同，也不是同一批请求全部停住。每点含requestStartedDelta/requestEndedDelta与区间CPU占比processCpuPercent。
- 没有线索并不代表无卡顿；小于采样窗口/阈值的停顿可能漏掉。

报告仅包含显式允许的阶段名、计数、时间、进程资源，不含任务ID、文件名、路径、账号密码、代理地址、设备标识、异常原文或请求体。
未知请求阶段统一为 OtherRequest。不要把源TXT、results.sqlite或完整data目录作为采样报告发送。
诊断端点沿用后台认证，并额外限制本地管理员；独立于文件接口串行门闩。

## 范围

macOS可运行离线引擎/HTTP/采样器测试，并交叉构建 Windows UI；不能证明 Windows 按钮实点或真实卡顿根因。
如果界面已完全卡死，按钮也无法点击；可在复现前点击，采样线程会记录随后发生的界面停顿。未实现常驻堆栈/系统转储。

界面将原“并发”明确标为“账号处理中/配置”，不再暗示该数等于HTTP请求数；活动阶段包含设备准备。

已复现并修正一处非网络阻塞：DevicePoolState原先持有工作区全局锁调用可能读取设备文件/SQLite的Inventory；现在仅在复制池引用时持锁，库存查询在锁外进行。延迟库存查询的离线夹具中，原版会阻塞任务快照读取，修订版不会。此结果不等于已确定截图实机根因。
