# Codex 命名 profile 契约核验

核验日：2026-12-03。只访问 OpenAI 官方公开仓库；不访问本机 Codex 用户配置或认证文件。

`git ls-remote https://github.com/openai/codex.git refs/tags/rust-v0.173.0 'refs/tags/rust-v0.173.0^{}'` 返回 annotated tag `1920a2494b8717bb64337a9b49a3fac4af586109`、剥离提交 `fcff6f6317b59220fa4a928b10c8f75cc706960d`。这是本次适配固定基线，不宣称其他版本已验证。

| 官方源码路径（同一 tag） | SHA256（下载原始字节） | 采用的契约 |
| --- | --- | --- |
| codex-rs/utils/cli/src/shared_options.rs | 6EEFB5FCF0545FCA54FFA1F80A6D3630C8D9B61EC449466D5834AC9C489F76D8 | `--profile` / `-p` 选择 CODEX_HOME 内的 `<name>.config.toml`。 |
| codex-rs/config/src/loader/mod.rs | 151EFB03EA13C8765367D25B0269C8DE0AD62B0789994EFFDB516ABF49DB08FE | 命名文件叠加在基础 user config 之上；项目与运行时层可继续覆盖。基础配置同名 legacy profile/table 会导致明确拒绝。 |
| codex-rs/model-provider-info/src/lib.rs | 6EF704CA8B8A68387477D320148434185AE4F3E8E0D5B0653583280F29FE6988 | Responses provider 的 name、base_url、wire_api、requires_openai_auth、env_key；env_key 是变量名称而非密钥。 |

下载路径为官方 `https://raw.githubusercontent.com/openai/codex/rust-v0.173.0/` 加上述源码路径，研究副本仅存于被忽略的 `artifacts/api-hub-clients/codex-v0173-{cli,loader,provider}.rs`，不进入产品程序集。产品采用契约独立实现，未复制上游 Rust 实现。

此前尝试读取旧路径 `codex-rs/core/src/model_provider_info.rs` 返回 404，原因是模块已拆出；不能把错误路径的 404 解读为 tag 不存在。GitHub MCP 返回认证失败，故使用无凭据的官方 raw HTTP 访问；Context7 的官方仓库索引用于定位新模块，再以固定 tag 的实际文件核对。

验证范围是命名文件路径、CLI 选择与 provider 字段。未运行真实账户模型请求、未验证本机安装版本或所有配置优先级组合，也不据此迁移旧 `[profiles]` 内容。UI 需显示该边界及 CODEX_HOME 必须一致。
