# WebUtau 双模式部署与运维指南

WebUtau 在同一套代码库中原生支持两种运行形态，互不干扰：

1. **客户端 / 本地模式（`DeploymentMode=Local`，默认）**：零外部依赖，适合普通用户通过 Tauri 桌面版或 `./dev-mac.sh` / `dev.bat` 本地运行，完整保留本地声库上传与 Quick Tunnel 临时分享。
2. **完整互联网服务模式（`DeploymentMode=Internet`）**：适合服务方在 Linux + NVIDIA GPU（如 L4 24GB）上部署多用户公网在线服务，采用 **Nginx + 无状态 .NET 10 LTS API + 独立 Linux CUDA Worker + PostgreSQL + Redis + S3/R2（或 MinIO）** 架构。

---

## 一、 模式 1：客户端 / 本地直接运行（零配置）

保持原习惯不变（默认即 `Local` 模式，使用 `.NET 8` 与本地进程内引擎）：

```bash
# macOS
./dev-mac.sh

# Windows
dev.bat
```

本地声库放在 `server/voicebanks/` 下（支持按语言/系列建任意子目录分类，原生兼容最新版 `dur_type: rel`、`dsmain/` 与内置 `dsvocoder` 声库）。

---

## 二、 模式 2：完整互联网服务版（Docker Compose）

### 1. 准备配置与只读声库目录

```bash
cp deploy/.env.example deploy/.env
# 编辑 deploy/.env：务必修改 WEBUTAU_GUEST_SESSION_SECRET、POSTGRES_PASSWORD、WEBUTAU_PUBLIC_ORIGIN
```

将已核验授权的声库放到 `WEBUTAU_VOICEBANKS_HOST_DIR` 指定目录（默认 `server/voicebanks/`），Worker 会以**只读（`:ro`）**挂载，公网禁止上传或覆写声库。

### 2. 启动服务

- **Linux + NVIDIA L4 GPU 生产部署（含本地 MinIO 对象存储）**：
  ```bash
  docker compose --env-file deploy/.env \
    -f deploy/docker-compose.yml \
    -f deploy/docker-compose.gpu.yml \
    --profile minio \
    up -d --build
  ```
- **外接 Cloudflare R2 / AWS S3（不启动本地 MinIO）**：
  在 `deploy/.env` 中填入 R2/S3 Endpoint 与密钥，去掉 `--profile minio` 即可：
  ```bash
  docker compose --env-file deploy/.env \
    -f deploy/docker-compose.yml \
    -f deploy/docker-compose.gpu.yml \
    up -d --build
  ```
- **无 GPU 环境 / macOS 本机全栈联调（CPU Worker）**：
  ```bash
  docker compose --env-file deploy/.env \
    -f deploy/docker-compose.yml \
    --profile minio \
    up -d --build
  ```

### 3. 公网 HTTPS 接入与横向扩展

- **固定域名接入**：前置 Cloudflare Named Tunnel 或外层 TLS 反向代理指向 Nginx（`WEBUTAU_HTTP_PORT`），并在 `deploy/.env` 中开启 `WEBUTAU_TRUST_CF_IP=true`（如经 Cloudflare 代理）。
- **水平扩展**：
  - API 无状态，可直接 `--scale api=2`；
  - 多卡/多机 GPU Worker 只需为每个 Worker 指定唯一 `WEBUTAU_WORKER_ID` 并连接到同一套 PostgreSQL / Redis / S3。

### 4. 健康检查与 GPU 验收清单

```bash
# 1. API 存活与全栈就绪（需 Postgres + Redis + S3 + 至少 1 台就绪 Worker 全部正常）
curl -i http://127.0.0.1:8080/healthz
curl -i http://127.0.0.1:8080/readyz

# 2. 确认公网封禁本地上传接口（必须返回 403）
curl -i -X POST http://127.0.0.1:8080/api/voicebanks/upload

# 3. 确认跨源隔离头生效（SharedArrayBuffer 必需）
curl -sI http://127.0.0.1:8080/ | grep -iE "cross-origin-"

# 4. L4 GPU Worker 内部探针与 CUDA 确认
docker compose -f deploy/docker-compose.yml exec worker curl -fsS http://127.0.0.1:38520/readyz
docker compose -f deploy/docker-compose.yml exec worker nvidia-smi
```
