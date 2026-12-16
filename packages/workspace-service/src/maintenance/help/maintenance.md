# 离线备份校验

运行包内 Node 和 service/data-lifecycle-service.mjs，传入 capabilities 查看支持范围。
使用 verify-backup --manifest <manifest.json 的绝对路径> --sha256 <备份回执中的 manifestHash> 核验已提交备份。
摘要必须来自可信回执。校验只读取已声明的检查点文件，外部工程不跟随，凭据需重新绑定。
返回值中的 absent 表示缺少该域的检查点，isolated 表示仍需域服务核验，任何结果都不授权还原、激活或擦除。
文件异常、缺依赖、未来版本和不受支持的操作均会返回非零退出码。
