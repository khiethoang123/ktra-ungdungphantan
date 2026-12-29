# BÁO CÁO BÀI TẬP LỚN
## Học phần: Phát triển ứng dụng phân tán
### Đề tài 05: Hệ thống xử lý tệp bất đồng bộ

---

## 1. Mô tả bài toán
Trong các ứng dụng thực tế (hệ thống quản lý tài liệu, mạng xã hội, thương mại điện tử), các tác vụ xử lý tệp như nén tệp, tạo ảnh thu nhỏ (thumbnail), hoặc chuyển đổi định dạng thường tốn nhiều thời gian CPU và I/O. Nếu xử lý đồng bộ trực tiếp trong luồng HTTP request của API:
- Client phải chờ lâu và dễ gặp lỗi timeout.
- Khi số lượng yêu cầu tăng đột biến, API bị nghẽn tài nguyên và không phản hồi được các request nhẹ khác.
- Nếu quá trình xử lý gặp sự cố giữa chừng, người dùng mất toàn bộ yêu cầu.

Giải pháp là xây dựng **Hệ thống xử lý tệp bất đồng bộ** theo mô hình Producer – Message Broker – Consumer:
- **File API** tiếp nhận tệp, ghi metadata vào **PostgreSQL**, tạo job ở trạng thái `Pending`, đưa thông điệp vào **RabbitMQ** và trả phản hồi nhanh (`202 Accepted`).
- **Processing Worker** chạy độc lập trong nền, tiêu thụ job từ RabbitMQ, thực thi thao tác xử lý tệp, lưu kết quả vào vùng lưu trữ dùng chung (**File Storage**) và cập nhật trạng thái (`Processing` → `Completed` / `Failed`).
- **Web Client** cung cấp giao diện trực quan để tải tệp, tạo job, theo dõi trạng thái thời gian thực và tải kết quả.

---

## 2. Phân tích yêu cầu

### 2.1. Yêu cầu chức năng
1. Cho phép gửi tệp lên hệ thống (`POST /files`).
2. Tạo job xử lý với trạng thái ban đầu `Pending` (`POST /jobs`).
3. Đưa job vào hàng đợi RabbitMQ.
4. Worker nhận job từ hàng đợi và thực hiện 1 trong 3 thao tác cụ thể:
   - `compress`: nén tệp thành `.zip`.
   - `thumbnail`: tạo ảnh thu nhỏ giữ tỉ lệ khung hình (PNG/JPG/WebP).
   - `convert`: chuyển đổi định dạng ảnh (`png`, `jpg`, `webp`, `bmp`) hoặc văn bản/dữ liệu (`csv → json`, `md → html`, `txt → json/txt uppercase|lowercase`).
5. Cập nhật trạng thái vòng đời job: `Pending`, `Processing`, `Completed`, `Failed`.
6. Lưu đường dẫn và metadata của tệp kết quả sau khi xử lý.
7. Tra cứu trạng thái job theo mã job (`GET /jobs/{id}`) và danh sách có bộ lọc (`GET /jobs`).
8. Cho phép tải kết quả đã xử lý (`GET /files/{id}/result` và endpoint tiện ích `GET /jobs/{id}/result`).

### 2.2. Yêu cầu phi chức năng & kỹ thuật
- Ngôn ngữ C#, nền tảng **.NET 10**, API theo **ASP.NET Core Minimal API**.
- Các service chạy độc lập, mỗi service .NET có `Dockerfile` riêng và khởi chạy toàn hệ thống bằng `docker-compose.yml`.
- Giao tiếp giữa các container sử dụng Docker network (`async_file_net`) và service name (`postgres`, `rabbitmq`, `file-api`).
- Tách cấu hình môi trường khỏi mã nguồn qua biến môi trường và `.env.example`.
- Đảm bảo **logging có cấu trúc**, **Correlation ID** xuyên suốt các thành phần và khả năng **tự phục hồi** khi một thành phần tạm dừng.

---

## 3. Kiến trúc hệ thống

```mermaid
flowchart TB
    subgraph Host["Người dùng / Trình duyệt"]
        Browser["Browser"]
    end

    subgraph DockerNet["Docker Network: async_file_net"]
        Web["Web Client Container\n(:5000 -> :8080)"]
        API["File API Container\n(:5001 -> :8080)"]
        Outbox["OutboxDispatcherService\n(BackgroundService)"]
        MQ["RabbitMQ Broker\n(:5672 / UI :15672)"]
        Worker["Processing Worker Container\n(BackgroundService)"]
        DB[("PostgreSQL 16\n(:5432)")]
        Vol[("Shared Docker Volume\nfile_storage (/data/storage)")]
    end

    Browser -->|HTTP| Web
    Web -->|Proxy /api/* -> http://file-api:8080| API
    API -->|EF Core / Npgsql| DB
    Outbox -.->|Quét job Pending chưa gửi| DB
    API -->|BasicPublishAsync| MQ
    Outbox -.->|Retry publish khi RabbitMQ sống lại| MQ
    MQ -->|BasicConsumeAsync (Manual ACK)| Worker
    Worker -->|Cập nhật trạng thái| DB
    API -->|Ghi upload / Đọc result| Vol
    Worker -->|Đọc upload / Ghi result| Vol
```

---

## 4. Thiết kế các thành phần

### 4.1. Thư viện dùng chung (`AsyncFileProcessing.Shared`)
- **Entities:** `FileRecord` (bảng `files`), `ProcessingJob` (bảng `processing_jobs`, có cờ outbox `IsPublished`, `PublishedAt`, `RetryCount`, `MaxRetries`, `CorrelationId`).
- **Enums:** `JobStatus` (`Pending`, `Processing`, `Completed`, `Failed`), `ProcessingType` (`Compress`, `Thumbnail`, `Convert`).
- **Contracts:** `JobMessage` (payload JSON gửi qua RabbitMQ) và các DTO `CreateJobRequest`, `FileResponse`, `JobResponse`, `PagedResponse<T>`, `ErrorResponse`.
- **Messaging:** `RabbitMqOptions` và `RabbitMqTopology` khai báo cấu trúc exchange/queue bền vững (durable).
- **Persistence:** `AppDbContext` và `DbInitializer` (có retry khi PostgreSQL khởi động chậm).

### 4.2. File API (`src/Services/FileApi`)
- Endpoint theo chuẩn Minimal API (`FileEndpoints`, `JobEndpoints`).
- `CorrelationIdMiddleware`: gán và lan truyền `X-Correlation-ID`.
- `JobPublisher`: publish message bất đồng bộ bằng `RabbitMQ.Client` v7 với `Persistent = true`, tự reset và tạo lại kết nối nếu bị ngắt.
- `OutboxDispatcherService`: quét các job `Status = Pending && IsPublished = false` mỗi 3 giây để gửi bù khi RabbitMQ hồi phục.

### 4.3. Processing Worker (`src/Services/ProcessingWorker`)
- Quản lý các bộ xử lý thông qua interface `IFileProcessor` (dễ mở rộng thêm loại xử lý mới):
  - `CompressProcessor` (dùng `System.IO.Compression.ZipArchive`).
  - `ThumbnailProcessor` (dùng `SixLabors.ImageSharp`).
  - `ConvertProcessor` (chuyển đổi ảnh bằng `ImageSharp`, `csv → json`, `md → html`, `txt → json/txt`).
- Xử lý lỗi phân biệt rõ:
  - `PermanentProcessingException` (tệp thiếu, sai định dạng, corrupt): ghi `Failed`, gửi sang DLQ ngay.
  - Lỗi tạm thời: tăng `RetryCount`, đưa vào `file.jobs.retry.queue` (delay TTL 5s rồi quay lại queue chính). Vượt `MaxRetries` thì đánh dấu `Failed` và chuyển sang DLQ.

### 4.4. Web Client (`src/Clients/WebClient`)
- Giao diện web tiếng Việt responsive gồm: thanh trạng thái sức khỏe (API / DB / RabbitMQ), form upload kéo thả, form tạo job theo loại xử lý, bảng theo dõi job tự động làm mới 2 giây và danh sách tệp đã upload.
- Tích hợp reverse proxy `/api/*` → `http://file-api:8080`, tránh lỗi CORS và thể hiện rõ giao tiếp giữa container qua Docker network.

---

## 5. Cơ chế giao tiếp phân tán & chịu lỗi

```mermaid
sequenceDiagram
    actor User
    participant API as File API
    participant DB as PostgreSQL
    participant MQ as RabbitMQ
    participant W as Processing Worker
    participant FS as File Storage

    User->>API: POST /files (multipart upload)
    API->>FS: Lưu tệp vào /data/storage/uploads
    API->>DB: INSERT FileRecord
    API-->>User: 201 Created (fileId)

    User->>API: POST /jobs (fileId, processingType, options)
    API->>DB: INSERT ProcessingJob (Pending, IsPublished=false)
    API->>MQ: Publish JobMessage (persistent)
    alt RabbitMQ khả dụng
        API->>DB: UPDATE IsPublished=true
    else RabbitMQ tạm dừng
        Note over API,DB: OutboxDispatcherService sẽ gửi lại khi RabbitMQ phục hồi
    end
    API-->>User: 202 Accepted (jobId, status=Pending)

    MQ->>W: Deliver JobMessage (autoAck=false)
    W->>DB: Kiểm tra idempotency (bỏ qua nếu Completed)
    W->>DB: UPDATE Status=Processing
    W->>FS: Đọc tệp nguồn & ghi tệp kết quả
    W->>DB: UPDATE Status=Completed, ResultPath, ResultSizeBytes
    W->>MQ: BasicAck

    User->>API: GET /files/{id}/result
    API->>DB: Tra cứu job Completed
    API->>FS: Đọc luồng tệp kết quả
    API-->>User: 200 OK (download file)
```

### Topology hàng đợi RabbitMQ
| Thành phần | Tên | Chức năng |
|---|---|---|
| Main Exchange | `file.jobs.exchange` (direct, durable) | Nhận job mới từ API hoặc job quay lại từ Retry Queue |
| Main Queue | `file.jobs.queue` (durable) | Worker tiêu thụ job với `prefetchCount = 1`, `autoAck = false` |
| Retry Exchange / Queue | `file.jobs.retry.exchange` / `file.jobs.retry.queue` | Giữ message lỗi tạm thời theo `x-message-ttl` (5s), hết hạn tự chuyển về Main Exchange |
| Dead-Letter Exchange / Queue | `file.jobs.dlx` / `file.jobs.dlq` | Lưu các message lỗi vĩnh viễn hoặc vượt `MaxRetries` để kiểm tra |

---

## 6. Triển khai hệ thống
Toàn bộ 5 container (`postgres`, `rabbitmq`, `file-api`, `processing-worker`, `web-client`) được định nghĩa trong `docker-compose.yml`, kết nối qua mạng nội bộ `async_file_net` và dùng 3 volume (`postgres_data`, `rabbitmq_data`, `file_storage`).

Lệnh khởi chạy:
```powershell
docker compose up --build -d
```

---

## 7. Kết quả thực hiện & kiểm thử
- **Build & Unit Tests:** Dự án biên dịch thành công trên .NET 10 SDK (`dotnet build AsyncFileProcessing.sln`) và vượt qua bộ unit test `xUnit` kiểm tra đầy đủ 3 processor (`CompressProcessor`, `ThumbnailProcessor`, `ConvertProcessor`), xử lý ngoại lệ vĩnh viễn và truy vấn `AppDbContext`.
- **Chức năng end-to-end:** Hỗ trợ đầy đủ 5 API tối thiểu theo đề bài và các API mở rộng (`GET /files`, `GET /files/{id}`, `GET /jobs/{id}/result`, `/health*`).
- **Tính chịu lỗi:**
  - Nếu Worker dừng tạm thời, job được lưu bền vững trong RabbitMQ và tự xử lý khi Worker chạy lại.
  - Nếu RabbitMQ dừng tạm thời, API vẫn tiếp nhận `POST /jobs` (nhờ Outbox), sau đó `OutboxDispatcherService` tự đẩy bù khi RabbitMQ hồi phục.
  - Message trùng lặp được xử lý an toàn nhờ kiểm tra Idempotency.

---

## 8. Đánh giá và hướng mở rộng
### Ưu điểm
- Kiến trúc phân tán rõ ràng, tách biệt hoàn toàn giữa tiếp nhận HTTP (API) và tác vụ nặng (Worker).
- Tích hợp sẵn nhiều cơ chế thực tế trong hệ thống phân tán: Outbox pattern, Manual ACK, Retry Queue (TTL), Dead-Letter Queue, Idempotent consumer, Correlation ID, Health check.
- Có thể dễ dàng **scale ngang** nhiều instance `processing-worker` (`docker compose up -d --scale processing-worker=3`) để tăng năng lực xử lý.

### Hướng mở rộng
- Thay shared volume bằng Object Storage (MinIO / S3) để chạy đa node thực sự.
- Tích hợp **SignalR** đẩy trạng thái job real-time lên Web Client thay vì polling.
- Bổ sung xác thực/phân quyền (JWT) và giới hạn tốc độ (rate limiting).
- Tích hợp OpenTelemetry / Serilog + Seq để tập trung hoá log và trace.
