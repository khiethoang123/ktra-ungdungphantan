const el = {
  healthApi: document.getElementById("healthApi"),
  healthDb: document.getElementById("healthDb"),
  healthRabbit: document.getElementById("healthRabbit"),
  uploadForm: document.getElementById("uploadForm"),
  dropzone: document.getElementById("dropzone"),
  fileInput: document.getElementById("fileInput"),
  selectedFileName: document.getElementById("selectedFileName"),
  uploadBtn: document.getElementById("uploadBtn"),
  uploadMessage: document.getElementById("uploadMessage"),
  jobForm: document.getElementById("jobForm"),
  jobFileSelect: document.getElementById("jobFileSelect"),
  processingType: document.getElementById("processingType"),
  optionsCompress: document.getElementById("optionsCompress"),
  optionsThumbnail: document.getElementById("optionsThumbnail"),
  optionsConvert: document.getElementById("optionsConvert"),
  compressLevel: document.getElementById("compressLevel"),
  thumbWidth: document.getElementById("thumbWidth"),
  thumbHeight: document.getElementById("thumbHeight"),
  thumbFormat: document.getElementById("thumbFormat"),
  convertFormat: document.getElementById("convertFormat"),
  convertMode: document.getElementById("convertMode"),
  createJobBtn: document.getElementById("createJobBtn"),
  jobMessage: document.getElementById("jobMessage"),
  filterStatus: document.getElementById("filterStatus"),
  filterType: document.getElementById("filterType"),
  autoRefresh: document.getElementById("autoRefresh"),
  refreshBtn: document.getElementById("refreshBtn"),
  jobsTableBody: document.getElementById("jobsTableBody"),
  filesTableBody: document.getElementById("filesTableBody"),
  filesCount: document.getElementById("filesCount")
};

let refreshTimer = null;

function formatBytes(bytes) {
  if (bytes == null) return "-";
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  return `${(bytes / (1024 * 1024)).toFixed(2)} MB`;
}

function shortId(id) {
  return id ? id.slice(0, 8) : "-";
}

function escapeHtml(str) {
  const div = document.createElement("div");
  div.textContent = str ?? "";
  return div.innerHTML;
}

function setFeedback(node, text, isError = false) {
  node.textContent = text;
  node.className = `feedback ${isError ? "err" : "ok"}`;
}

function setPill(node, label, status) {
  node.textContent = `${label}: ${status}`;
  if (status === "Healthy") node.className = "pill pill-ok";
  else if (status === "Degraded") node.className = "pill pill-warn";
  else node.className = "pill pill-err";
}

function statusPill(status) {
  switch (status) {
    case "Completed": return `<span class="pill pill-ok">Completed</span>`;
    case "Processing": return `<span class="pill pill-info">Processing</span>`;
    case "Failed": return `<span class="pill pill-err">Failed</span>`;
    default: return `<span class="pill pill-warn">Pending</span>`;
  }
}

function updateOptionsUI() {
  const type = el.processingType.value;
  el.optionsCompress.classList.toggle("hidden", type !== "compress");
  el.optionsThumbnail.classList.toggle("hidden", type !== "thumbnail");
  el.optionsConvert.classList.toggle("hidden", type !== "convert");
}

function buildOptionsPayload() {
  const type = el.processingType.value;
  if (type === "compress") {
    return { level: el.compressLevel.value };
  }
  if (type === "thumbnail") {
    return {
      width: Number(el.thumbWidth.value) || 256,
      height: Number(el.thumbHeight.value) || 256,
      format: el.thumbFormat.value
    };
  }
  return {
    targetFormat: el.convertFormat.value,
    mode: el.convertMode.value
  };
}

async function checkHealth() {
  try {
    const res = await fetch("/api/health");
    if (!res.ok) throw new Error(`HTTP ${res.status}`);
    const data = await res.json();
    setPill(el.healthApi, "API", data.status || "Healthy");
    setPill(el.healthDb, "DB", data.dependencies?.database || "Unknown");
    setPill(el.healthRabbit, "RabbitMQ", data.dependencies?.rabbitmq || "Unknown");
  } catch {
    setPill(el.healthApi, "API", "Unhealthy");
    setPill(el.healthDb, "DB", "Unknown");
    setPill(el.healthRabbit, "RabbitMQ", "Unknown");
  }
}

async function loadFiles() {
  try {
    const res = await fetch("/api/files");
    if (!res.ok) return;
    const files = await res.json();

    el.filesCount.textContent = `${files.length} tệp`;
    const previousSelection = el.jobFileSelect.value;

    if (files.length === 0) {
      el.jobFileSelect.innerHTML = `<option value="">-- Chưa có tệp nào --</option>`;
      el.filesTableBody.innerHTML = `<tr><td colspan="6" class="empty">Chưa có tệp nào được tải lên</td></tr>`;
      return;
    }

    el.jobFileSelect.innerHTML = files.map(f =>
      `<option value="${escapeHtml(f.id)}">${escapeHtml(f.originalFileName)} (${formatBytes(f.sizeBytes)})</option>`
    ).join("");

    if (previousSelection && files.some(f => f.id === previousSelection)) {
      el.jobFileSelect.value = previousSelection;
    }

    el.filesTableBody.innerHTML = files.map(f => `
      <tr>
        <td class="mono" title="${escapeHtml(f.id)}">${shortId(f.id)}</td>
        <td><strong>${escapeHtml(f.originalFileName)}</strong></td>
        <td class="mono">${escapeHtml(f.contentType)}</td>
        <td>${formatBytes(f.sizeBytes)}</td>
        <td class="muted">${new Date(f.createdAt).toLocaleString("vi-VN")}</td>
        <td>
          <button type="button" class="btn btn-secondary btn-sm" onclick="selectFileForJob('${escapeHtml(f.id)}')">Tạo job</button>
          ${f.latestResultUrl
            ? `<a class="btn btn-accent btn-sm" href="/api${escapeHtml(f.latestResultUrl)}">Tải kết quả mới nhất</a>`
            : ""}
        </td>
      </tr>
    `).join("");
  } catch (err) {
    console.error("Failed loading files", err);
  }
}

async function loadJobs() {
  try {
    const params = new URLSearchParams({ pageSize: "50" });
    if (el.filterStatus.value) params.set("status", el.filterStatus.value);
    if (el.filterType.value) params.set("processingType", el.filterType.value);

    const res = await fetch(`/api/jobs?${params.toString()}`);
    if (!res.ok) return;
    const paged = await res.json();
    const jobs = paged.items || [];

    if (jobs.length === 0) {
      el.jobsTableBody.innerHTML = `<tr><td colspan="9" class="empty">Chưa có job nào phù hợp bộ lọc</td></tr>`;
      return;
    }

    el.jobsTableBody.innerHTML = jobs.map(j => {
      let infoCell = `<span class="muted">—</span>`;
      if (j.status === "Completed") {
        infoCell = `<div><strong>${escapeHtml(j.resultFileName)}</strong></div><div class="muted">${formatBytes(j.resultSizeBytes)} · ${escapeHtml(j.resultContentType)}</div>`;
      } else if (j.errorMessage) {
        infoCell = `<div class="error-text">${escapeHtml(j.errorMessage)}</div>`;
      }

      const outboxBadge = j.isPublished
        ? `<span class="pill pill-ok">Đã gửi</span>`
        : `<span class="pill pill-warn">Chờ gửi</span>`;

      const actionCell = j.status === "Completed" && j.resultDownloadUrl
        ? `<a class="btn btn-accent btn-sm" href="/api${escapeHtml(j.resultDownloadUrl)}">Tải về</a>`
        : `<span class="muted">Chưa sẵn sàng</span>`;

      return `
        <tr>
          <td class="mono" title="${escapeHtml(j.id)}">${shortId(j.id)}</td>
          <td>${escapeHtml(j.originalFileName)}</td>
          <td><span class="badge">${escapeHtml(j.processingType)}</span></td>
          <td>${statusPill(j.status)}</td>
          <td>${outboxBadge}</td>
          <td class="mono">${j.retryCount}/${j.maxRetries}</td>
          <td class="mono" title="${escapeHtml(j.correlationId)}">${shortId(j.correlationId)}</td>
          <td>${infoCell}</td>
          <td>${actionCell}</td>
        </tr>
      `;
    }).join("");
  } catch (err) {
    console.error("Failed loading jobs", err);
  }
}

window.selectFileForJob = function (fileId) {
  el.jobFileSelect.value = fileId;
  el.jobForm.scrollIntoView({ behavior: "smooth", block: "center" });
};

async function refreshAll() {
  await Promise.all([checkHealth(), loadFiles(), loadJobs()]);
}

function setupAutoRefresh() {
  if (refreshTimer) {
    clearInterval(refreshTimer);
    refreshTimer = null;
  }
  if (el.autoRefresh.checked) {
    refreshTimer = setInterval(refreshAll, 2000);
  }
}

// Drag & drop events
["dragenter", "dragover"].forEach(evt => {
  el.dropzone.addEventListener(evt, e => {
    e.preventDefault();
    el.dropzone.classList.add("dragover");
  });
});
["dragleave", "drop"].forEach(evt => {
  el.dropzone.addEventListener(evt, e => {
    e.preventDefault();
    el.dropzone.classList.remove("dragover");
  });
});
el.dropzone.addEventListener("drop", e => {
  if (e.dataTransfer?.files?.length) {
    el.fileInput.files = e.dataTransfer.files;
    el.selectedFileName.textContent = `${e.dataTransfer.files[0].name} (${formatBytes(e.dataTransfer.files[0].size)})`;
  }
});
el.fileInput.addEventListener("change", () => {
  const f = el.fileInput.files?.[0];
  el.selectedFileName.textContent = f
    ? `${f.name} (${formatBytes(f.size)})`
    : "Chưa chọn tệp nào";
});

el.uploadForm.addEventListener("submit", async e => {
  e.preventDefault();
  const f = el.fileInput.files?.[0];
  if (!f) {
    setFeedback(el.uploadMessage, "Vui lòng chọn tệp trước khi tải lên.", true);
    return;
  }

  el.uploadBtn.disabled = true;
  setFeedback(el.uploadMessage, "Đang tải tệp lên…");

  try {
    const formData = new FormData();
    formData.append("file", f);

    const res = await fetch("/api/files", { method: "POST", body: formData });
    const data = await res.json();
    if (!res.ok) throw new Error(data.detail || data.error || `HTTP ${res.status}`);

    setFeedback(el.uploadMessage, `Đã tải lên thành công: ${data.originalFileName} (ID: ${shortId(data.id)})`);
    el.uploadForm.reset();
    el.selectedFileName.textContent = "Hỗ trợ ảnh (PNG, JPG, WebP, BMP, GIF), CSV, Markdown, TXT hoặc tệp bất kỳ để nén ZIP";
    await loadFiles();
    el.jobFileSelect.value = data.id;
  } catch (err) {
    setFeedback(el.uploadMessage, `Lỗi tải tệp: ${err.message}`, true);
  } finally {
    el.uploadBtn.disabled = false;
  }
});

el.jobForm.addEventListener("submit", async e => {
  e.preventDefault();
  const fileId = el.jobFileSelect.value;
  if (!fileId) {
    setFeedback(el.jobMessage, "Vui lòng tải lên và chọn một tệp nguồn.", true);
    return;
  }

  el.createJobBtn.disabled = true;
  setFeedback(el.jobMessage, "Đang tạo job xử lý…");

  try {
    const payload = {
      fileId,
      processingType: el.processingType.value,
      options: buildOptionsPayload()
    };

    const res = await fetch("/api/jobs", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(payload)
    });
    const data = await res.json();
    if (!res.ok) throw new Error(data.detail || data.error || `HTTP ${res.status}`);

    const pubNote = data.isPublished
      ? "đã đưa vào RabbitMQ"
      : "RabbitMQ tạm dừng → lưu Outbox chờ tự động gửi lại";
    setFeedback(el.jobMessage, `Đã tạo Job ${shortId(data.id)} (${data.status}, ${pubNote})`);
    await loadJobs();
  } catch (err) {
    setFeedback(el.jobMessage, `Lỗi tạo job: ${err.message}`, true);
  } finally {
    el.createJobBtn.disabled = false;
  }
});

el.processingType.addEventListener("change", updateOptionsUI);
el.filterStatus.addEventListener("change", loadJobs);
el.filterType.addEventListener("change", loadJobs);
el.autoRefresh.addEventListener("change", setupAutoRefresh);
el.refreshBtn.addEventListener("click", refreshAll);

updateOptionsUI();
refreshAll();
setupAutoRefresh();
