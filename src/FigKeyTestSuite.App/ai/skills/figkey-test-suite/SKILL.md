---
name: figkey-test-suite
description: 通过 FigKey Test Suite 内置的 MCP 接口（figkey-test-suite）读取台架上位机的状态、执行日志、测试结果、历史记录和界面截图，分析调试、排查测试失败 / 软件卡住 / 设备连不上等问题；在软件允许时启动、停止测试，加载脚本，勾选和单步运行步骤。用户提到 FigKey Test Suite、台架上位机、酷翼 / 麦格纳 CCU 台架、测试失败原因、执行日志、Module 1..6 时使用。
---

# FigKey Test Suite 调试排查

FigKey Test Suite 是汽车电子测试台架（酷翼 / 麦格纳 CCU）的上位机，WPF 软件，连着程控电源、继电器 / RSU 机箱、CAN / LIN、车载以太网和多个 DUT（Module 1..6）。
软件内置 MCP 服务（工具名前缀 `figkey-test-suite`），本技能说明怎么用它排查问题。

## 连接

1. 在台架电脑的软件里：用户 → 操作员登录（管理员）→ 用户 → AI 接口（MCP）...，勾选“启用 AI 接口”，保存。
   默认地址 `http://127.0.0.1:47821/mcp`（MCP Streamable HTTP），请求头 `Authorization: Bearer <令牌>`。窗口里的“复制 JSON 配置”（`mcpServers` 格式）和“复制 TOML 配置”（`mcp_servers` 格式）给出含令牌的完整客户端配置。
2. 只支持 stdio 的客户端：命令写 `FigKey Test Suite.exe`，参数 `--mcp-stdio`，它转发到正在运行的软件，令牌自动读取。
3. 远程台架：接口只监听台架本机。先建 SSH 端口转发 `ssh -N -L 47821:127.0.0.1:47821 用户@台架`，再在本机按上面的地址连接（令牌是台架上的令牌）。
4. 连不上时：软件没开、接口没启用、端口被占（窗口状态行会写“启动失败”）、令牌不对（HTTP 401）。`GET http://127.0.0.1:47821/health` 不需要令牌，可用来测通断。

## 排查顺序

1. `get_status`：先看版本、工程、脚本、是否在运行（run.running / paused / shuttingDown）、当前 Module 和步骤、run.info（界面提示）、模拟还是实机（mode.simulation）、是否有待完成的安全断电（run.pendingHardwareShutdown），以及 `dialogs`（正在等操作员处理的弹框）。
2. `get_logs level="ERROR,WARN" limit=100`：最近的错误和警告。带 `[AI/MCP]` 的是 AI 接口做的操作。界面日志只保留最近 4000 行，更早的用：
   - `list_log_files root=app`：按天的软件日志 `yyyyMMdd.log`、异常日志 `app_exceptions_yyyyMMdd.log`、内存诊断文件。
   - `read_log_file file=today contains="ERROR"`、`read_log_file file=exceptions`、`read_log_file file=20261216.log tail=500`。
   - `list_log_files root=testlog` + `subdir` 进入本次运行的 TestLog 目录，读 CSV / 日志。
3. `get_results only_failed=true`（多工位加 `module=N`）：失败步骤的测量值、上下限、消息；要看报文加 `include_raw=true`。
4. 结合 `get_script` 看这一步的执行器、命令、超时、上下限，以及是否“缺台架资料”（unavailable）。
5. 设备问题看 `get_stations`（各 Module 的 ECU / Agent / T1 / TX 在线状态和最新电压电流温度）、`get_hardware`（连接地址、RSU 卡位和已接通信号）、`get_bench_config`（Bench.json）。
6. 历史对比：`get_history only_failed=true` → `get_history_run run_id=...`。
7. 软件卡住或变慢：`get_process_info`（内存、句柄、线程、界面线程 pingMs；它不依赖界面线程）、`list_windows`（是否有确认框挡住）、`screenshot`（看界面；`window=active` 截当前对话窗口）。

给结论时区分：日志 / 结果里已经确认的事实、合理推断、还没验证的假设；引用具体的日志行、步骤 ID 和测量值。

## 操作（需要软件里勾选“允许 AI 操作软件”）

| 工具 | 作用 |
| --- | --- |
| `start_test` | 与“启动”相同；可带 `rounds`、`duration_minutes`、`start_cycle`；模拟模式要 `confirm_simulation=true` |
| `stop_test reason=...` | 与“停止”相同，按收尾流程关电源；必须写原因 |
| `pause_resume_test` | 暂停 / 继续 |
| `load_script path=...` / `load_cycle_script` / `load_project` | 加载测试序列、电源循环表、工程（相对路径在 scripts、Test Sequence、Test Power、工程目录里找） |
| `select_steps mode=all/none/default/ids/only` | 勾选步骤（ids 可以是步骤 ID 或分组名） |
| `run_step id=... module=N` | 单独运行一个步骤并返回它的结果，适合反复验证某一步 |
| `set_module_enabled` / `show_tab` | 启用停用 Module、切换页签（截图前切到要看的页） |
| `wait_for_state state=idle` | 启动后等待测试结束（最长 600 秒，可多次调用） |

安全规则：

- 这是连着实物的台架。实机模式（mode.simulation=false）下启动测试会给产品上电、切换继电器；**启动、停止、加载前先向用户确认**，除非用户已经明确要求。
- 有测试在运行时不要加载脚本 / 工程、不要改勾选；要停测试先问用户，并在 reason 里写清原因。
- AI 不能替操作员点确认框。实机循环测试启动时的接线确认、停止确认等弹框出现时，告诉用户需要现场处理。
- 调试结束提醒用户关闭“允许 AI 操作软件”。

## 常见情况

- run.info 提示“没有加载脚本 / 电源配置”：先 `load_script` / `load_cycle_script`，再看 `get_status`。
- 步骤全是 SKIP / unavailable：脚本缺台架资料（矩阵点位、IO 配置），看 `get_logs contains="bench data"` 和 `get_bench_config`。
- 某个 Module 一直失败：比较 `get_stations` 里它与其他 Module 的连接和 ECU IP；看 `get_results module=N only_failed=true include_raw=true` 的报文。
- 界面不动：`get_process_info` 的 uiThread.responsive=false 说明界面线程卡住；dialogs 非空说明在等弹框；内存持续上涨看 memory 和 `list_log_files` 里的内存诊断文件。
