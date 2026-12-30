# Đề 5: Hệ thống Xử lý Tệp Bất đồng bộ

### Tên sinh viên: Hoàng Trung Khiết
### Lớp: CNTTK23A
### Đề tài: Đề 5 - Hệ thống xử lý tệp bất đồng bộ

---

# Hệ thống Xử lý Tệp Bất đồng bộ (Đề tài 05)

Bài tập lớn học phần **Phát triển ứng dụng phân tán**, xây dựng bằng **C# / .NET 10**, **ASP.NET Core Minimal API**, **RabbitMQ**, **PostgreSQL**, **Web Client** và **Docker Compose**.

## 1. Kiến trúc hệ thống

```mermaid
flowchart LR
    Client["Web Client (:5000)"] -->|REST via Docker Network| API["File API (:5001 -> :8080)"]
    API -->|Persist metadata & Outbox| DB[("PostgreSQL (:5432)")]
    API -->|Publish job message| MQ["RabbitMQ (:5672 / UI :15672)"]
    MQ -->|Consume with Manual ACK| Worker["Processing Worker"]
    Worker -->|Read source / Write result| Storage[("Shared Volume: /data/storage")]
    API -->|Save upload / Stream result| Storage
    Worker -->|Update job status| DB
```

### Các thành phần chính
| Service / Container | Công nghệ | Port (Host → Container) | Vai trò |
|---|---|---|---|
| `web-client` | ASP.NET Core Minimal API + HTML/CSS/JS | `5000 → 8080` | Giao diện web upload tệp, tạo job, theo dõi trạng thái trực tiếp, tải kết quả; reverse proxy `/api/*` → `http://file-api:8080` |
| `file-api` | ASP.NET Core Minimal API (.NET 10) | `5001 → 8080` | Tiếp nhận upload tệp, tạo job, lưu metadata vào PostgreSQL, publish message vào RabbitMQ + `OutboxDispatcherService` tự gửi lại nếu broker tạm dừng |
| `processing-worker` | .NET 10 BackgroundService + ImageSharp | Internal `8080` (health) | Consume job từ RabbitMQ, thực hiện nén ZIP / tạo thumbnail / chuyển đổi định dạng, cập nhật trạng thái vào DB |
| `rabbitmq` | RabbitMQ 3.13 Management | `5672`, UI `15672` | Hàng đợi thông điệp chính, Retry Queue (TTL) và Dead-Letter Queue (DLQ) |
| `postgres` | PostgreSQL 16 Alpine | `5432` | Lưu trữ bảng `files` và `processing_jobs` |
| `file_storage` | Docker Named Volume | `/data/storage` | Lưu trữ tệp gốc (`uploads/`) và tệp kết quả (`results/`), chia sẻ giữa `file-api` và `processing-worker` |

## 2. Cơ chế tin cậy & tính năng mở rộng đã tích hợp
- **Outbox Pattern nhẹ (`IsPublished`):** khi `POST /jobs`, job luôn được ghi vào PostgreSQL với `Status = Pending`. Nếu RabbitMQ tạm dừng, `OutboxDispatcherService` tự động phát hiện và gửi lại ngay khi RabbitMQ hoạt động trở lại.
- **Retry & Dead-Letter Queue (DLQ):**
  - `file.jobs.exchange` → `file.jobs.queue` (chính)
  - `file.jobs.retry.exchange` → `file.jobs.retry.queue` (TTL 5s, tự dead-letter ngược về `file.jobs.exchange` để thử lại lỗi tạm thời)
  - `file.jobs.dlx` → `file.jobs.dlq` (lưu các message lỗi vĩnh viễn hoặc vượt quá `MaxRetries`)
- **Idempotent Consumer:** worker kiểm tra trạng thái job trong DB trước khi xử lý; nếu đã `Completed` thì ACK và bỏ qua bản tin trùng lặp.
- **Correlation ID:** middleware tự đọc hoặc sinh `X-Correlation-ID`, gắn vào log scope, response header và RabbitMQ message để truy vết xuyên suốt từ Client → API → Queue → Worker.
- **Health Checks:** `/health/live`, `/health/ready`, `/health` trên các service .NET.
- **Auto-reconnect:** cả `JobPublisher` và `ProcessingWorker` tự khôi phục kết nối PostgreSQL/RabbitMQ mà không làm sập container.

## 3. Cấu trúc mã nguồn

```text
async-file-processing/
├── AsyncFileProcessing.sln
├── docker-compose.yml
├── .env.example
├── docs/
│   └── BAO_CAO.md
├── src/
│   ├── BuildingBlocks/AsyncFileProcessing.Shared/
│   ├── Services/FileApi/
│   │   └── Dockerfile
│   ├── Services/ProcessingWorker/
│   │   └── Dockerfile
│   └── Clients/WebClient/
│       └── Dockerfile
└── tests/AsyncFileProcessing.Tests/
```

## 4. Cài đặt và khởi chạy bằng Docker Compose

### Yêu cầu
- Docker Desktop (hoặc Docker Engine + Docker Compose v2).
- (Tuỳ chọn chạy local không Docker) .NET 10 SDK.

### Các bước chạy nhanh
1. Sao chép file biến môi trường (tuỳ chọn — `docker-compose.yml` đã có giá trị mặc định):
   ```powershell
   Copy-Item .env.example .env
   ```
2. Build và khởi chạy toàn bộ hệ thống:
   ```powershell
   docker compose up --build -d
   ```
3. Kiểm tra trạng thái container:
   ```powershell
   docker compose ps
   ```
4. Truy cập các giao diện:
   - **Web Client:** http://localhost:5000
   - **File API:** http://localhost:5001 (OpenAPI JSON: http://localhost:5001/openapi/v1.json)
   - **RabbitMQ Management UI:** http://localhost:15672 (tài khoản mặc định: `guest` / `guest`)
5. Dừng hệ thống:
   ```powershell
   docker compose down
   ```
   *(Thêm `-v` nếu muốn xoá cả dữ liệu PostgreSQL, RabbitMQ và file đã upload.)*

## 5. Danh sách API

### API tối thiểu theo đề bài
| Method | Endpoint | Mô tả |
|---|---|---|
| `POST` | `/files` | Tải tệp lên (`multipart/form-data`, trường `file`). Trả về `201 Created` |
| `POST` | `/jobs` | Tạo job xử lý (`compress`, `thumbnail`, `convert`). Trả về `202 Accepted` |
| `GET` | `/jobs/{id}` | Tra cứu chi tiết và trạng thái job |
| `GET` | `/jobs` | Danh sách job (lọc `?status=`, `?fileId=`, `?processingType=`, `?page=`, `?pageSize=`) |
| `GET` | `/files/{id}/result` | Tải kết quả đã xử lý của file `{id}` (tuỳ chọn `?jobId=...`) |

### API bổ sung
- `GET /files` — Danh sách tệp đã tải lên
- `GET /files/{id}` — Thông tin tệp và các job liên quan
- `GET /jobs/{id}/result` — Tải kết quả trực tiếp theo `jobId`
- `GET /health`, `GET /health/live`, `GET /health/ready` — Kiểm tra tình trạng service

### Ví dụ sử dụng nhanh (`curl`)
```bash
# 1. Upload tệp
curl -X POST http://localhost:5001/files -F "file=@sample.png"

# 2. Tạo job nén ZIP
curl -X POST http://localhost:5001/jobs \
  -H "Content-Type: application/json" \
  -d '{"fileId":"<FILE_ID>","processingType":"compress","options":{"level":"optimal"}}'

# 3. Tạo job thumbnail
curl -X POST http://localhost:5001/jobs \
  -H "Content-Type: application/json" \
  -d '{"fileId":"<FILE_ID>","processingType":"thumbnail","options":{"width":256,"height":256,"format":"webp"}}'

# 4. Tạo job chuyển đổi định dạng (png->jpg, csv->json, md->html, txt->txt/json)
curl -X POST http://localhost:5001/jobs \
  -H "Content-Type: application/json" \
  -d '{"fileId":"<FILE_ID>","processingType":"convert","options":{"targetFormat":"jpg"}}'

# 5. Kiểm tra trạng thái job
curl http://localhost:5001/jobs/<JOB_ID>

# 6. Tải tệp kết quả
curl -L http://localhost:5001/files/<FILE_ID>/result -o result.out
```

## 6. Kịch bản kiểm thử chịu lỗi (Demo khi vấn đáp)

1. **Worker tạm dừng:**
   ```powershell
   docker compose stop processing-worker
   ```
   Tạo 2–3 job trên Web Client → trạng thái giữ nguyên `Pending` (Outbox: `Đã gửi`). Xem message xếp hàng trong RabbitMQ UI (`file.jobs.queue`).
   ```powershell
   docker compose start processing-worker
   ```
   Worker tự động nhận và xử lý lần lượt các job → trạng thái chuyển `Processing` → `Completed`.

2. **RabbitMQ tạm dừng:**
   ```powershell
   docker compose stop rabbitmq
   ```
   Tạo job mới trên Web Client → API **vẫn trả về `202 Accepted`**, lưu job `Pending` với nhãn Outbox `Chờ gửi`.
   ```powershell
   docker compose start rabbitmq
   ```
   `OutboxDispatcherService` tự động gửi job bù sang RabbitMQ, `ProcessingWorker` kết nối lại và hoàn tất xử lý → không mất job!

3. **Lỗi vĩnh viễn → Dead-Letter Queue (DLQ):**
   Upload tệp `.txt`, tạo job `thumbnail` → Worker phát hiện tệp không phải ảnh, cập nhật `Status = Failed` kèm thông báo lỗi rõ ràng và đẩy message vào `file.jobs.dlq`.

## 7. Chạy unit test cục bộ

```powershell
dotnet build AsyncFileProcessing.sln
dotnet test AsyncFileProcessing.sln
```
