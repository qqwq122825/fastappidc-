# 默认关闭的成功账号自动跳过与1GiB性能校验（2026-12-02）

EXE：`D:\c#gsa\artifacts\skip-option-win-x64\NodeController.exe`；SHA256 `3eae8ab4b7b3bc64e3c74df1028564b70de160a3316bdfe1a11962c35a47f313`。原生与HTML任务设置提供“成功账号自动跳过”，新启动默认不勾选，勾选后新任务启用，运行中不可修改；继续任务沿用原任务保存的Options，不受当前勾选变化影响。

实测1GiB=1,073,741,824字节、1,048,576行；两种分布各OFF/ON/ON/OFF，全8次完整完成且全源SHA一致。2000为异步工作槽，并非2000系统线程。为测本地上限，强制1ms延迟、冷却0、设备次数Int32Max，每次2000个合成设备；没有真实账号/代理/设备注册服务请求。

- unique: OFF 9.96s / ON 35.44s；吞吐变化-72.03%；整机CPU均值8.63% / 3.18%；峰值工作集242.1/273.6MiB。
- repeated1024: OFF 15.17s / ON 13.22s；吞吐变化+3.30%；整机CPU均值6.15% / 9.97%；峰值工作集249.1/217.5MiB。

50%不是固定损耗；账号不重复时索引没有跳过收益，重复账号成功命中时减少后续本地校验。重复场景OFF两次10.37s/19.98s波动明显，不能据此保证提速；本地1ms工作极轻，跳过查索引也有成本。数据大小不能替代行数/重复度。CPU为目标进程用户+内核时间除墙钟和20逻辑CPU；I/O计数含缓存/逻辑I/O，不是物理盘带宽；同机缓存/调度没有严格控制，结果不是硬件容量保证。

同进程多核：当前成品PID41732的独立CPU接口8路约7.83等效核；当前引擎源引用的真实工作槽流水线PID35484，8路约7.37等效核（非替换成品EXE）。C#不存在传统CPython的全局解释器锁，但单条串行计算不会自动拆分；async I/O也不意味着CPU并行。

详细逐次资源/设备使用与原始输出：`D:\c#gsa\artifacts\SKIP_OPTION_1G_PERFORMANCE.json`；四角色复用既有路径。旧版本保留，不强制关闭用户窗口。旧下载锁/历史导出缓存问题仍未修。

本轮93/93单元、81/81API及成功跳过/暂停停止继续回归通过；既有暂停重启/停止续跑连续已提交前缀、在途缺口37、64位偏移测试记录保留。本轮界面/API/继续任务结果见VERIFICATION.txt。

官方参考：https://learn.microsoft.com/en-us/dotnet/csharp/asynchronous-programming/async-scenarios 、https://learn.microsoft.com/en-us/dotnet/standard/threading/the-managed-thread-pool 、https://docs.python.org/3/library/threading.html 。
