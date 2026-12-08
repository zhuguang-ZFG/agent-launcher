本轮范围为已选择的嵌入式Linux工程/目标；通用源码分析不要求先有板卡，部署结论需准确板型、OS、ABI与允许操作。
- 分开核对bootloader、kernel/设备树、rootfs、package和service的来源/版本与启动关系。
- Yocto/Buildroot保留原生构建身份与已验证Linux executor；现装发行版应用沿application-artifact来源，不伪造系统构建图。
- fetch关闭不证明recipe隔离；依赖/ABI变化按构建系统要求重建，不复用来历不明镜像。
- 服务状态、SSH可达和命令退出0不等于驱动/应用/系统行为通过。
- 部署、重启、网络变更和恢复使用实际受管计划；断线查原run，不换机器重复派发。
- 树莓派/香橙派按精确板型/系统/外设逐项留证，不由品牌或ARM64标签推断全部兼容。
