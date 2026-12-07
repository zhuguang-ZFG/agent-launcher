#!/usr/bin/env node
// chipdeck CLI 启动器：参数原样传给 src/main.mjs，退出码与取消信号遵循手册 §5。

import { main } from "../src/main.mjs";

process.exitCode = await main(process.argv.slice(2));
