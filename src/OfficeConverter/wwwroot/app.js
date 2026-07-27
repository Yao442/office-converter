'use strict';

const dropzone = document.getElementById('dropzone');
const fileInput = document.getElementById('fileInput');
const fileList = document.getElementById('fileList');
const convertBtn = document.getElementById('convertBtn');
const message = document.getElementById('message');
const selectionHeader = document.getElementById('selectionHeader');
const fileCount = document.getElementById('fileCount');
const totalSize = document.getElementById('totalSize');
const siteBanner = document.getElementById('siteBanner');

let selectedFiles = [];

async function loadBanner() {
  try {
    const response = await fetch('/api/banner');
    if (!response.ok) return;
    const { message: bannerMessage } = await response.json();
    if (bannerMessage) {
      siteBanner.textContent = bannerMessage;
      siteBanner.hidden = false;
    }
  } catch {
    // The banner is a non-critical enhancement; a failed fetch just leaves it hidden.
  }
}

loadBanner();

dropzone.addEventListener('click', () => fileInput.click());
dropzone.addEventListener('keydown', event => {
  if (event.key === 'Enter' || event.key === ' ') {
    event.preventDefault();
    fileInput.click();
  }
});
dropzone.addEventListener('dragover', (event) => {
  event.preventDefault();
  dropzone.classList.add('dragover');
});
dropzone.addEventListener('dragleave', () => dropzone.classList.remove('dragover'));
dropzone.addEventListener('drop', (event) => {
  event.preventDefault();
  dropzone.classList.remove('dragover');
  addFiles(event.dataTransfer.files);
});
fileInput.addEventListener('change', () => addFiles(fileInput.files));

function addFiles(fileListLike) {
  const incoming = Array.from(fileListLike);
  const availableSlots = Math.max(0, 20 - selectedFiles.length);
  selectedFiles.push(...incoming.slice(0, availableSlots));
  if (incoming.length > availableSlots) {
    message.textContent = 'Only the first 20 files were selected.';
    message.className = 'message err';
  } else {
    message.textContent = '';
    message.className = 'message';
  }
  fileInput.value = '';
  renderFileList();
}

function formatBytes(bytes) {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 ** 2) return `${(bytes / 1024).toFixed(1)} KB`;
  return `${(bytes / 1024 ** 2).toFixed(1)} MB`;
}

function renderFileList() {
  fileList.replaceChildren();
  selectedFiles.forEach((file, index) => {
    const item = document.createElement('li');
    const details = document.createElement('div');
    const name = document.createElement('span');
    name.className = 'file-name';
    name.textContent = file.name;
    const meta = document.createElement('span');
    meta.className = 'file-meta';
    meta.textContent = formatBytes(file.size);
    details.append(name, meta);
    const remove = document.createElement('button');
    remove.type = 'button';
    remove.className = 'remove-file';
    remove.setAttribute('aria-label', `Remove ${file.name}`);
    remove.textContent = '×';
    remove.addEventListener('click', () => {
      selectedFiles.splice(index, 1);
      renderFileList();
    });
    item.append(details, remove);
    fileList.appendChild(item);
  });
  selectionHeader.hidden = selectedFiles.length === 0;
  fileCount.textContent = `${selectedFiles.length} ${selectedFiles.length === 1 ? 'file' : 'files'} selected`;
  totalSize.textContent = formatBytes(selectedFiles.reduce((sum, file) => sum + file.size, 0));
  convertBtn.disabled = selectedFiles.length === 0;
  convertBtn.textContent = selectedFiles.length > 1
    ? `Convert ${selectedFiles.length} files`
    : 'Convert selected file';
}

function delay(milliseconds) {
  return new Promise(resolve => setTimeout(resolve, milliseconds));
}

async function responseError(response) {
  if (response.status === 401)
    return 'Windows authentication is required. Sign in with your domain account.';
  const body = await response.json().catch(() => null);
  return body?.detail ?? body?.title ?? `Server returned ${response.status}`;
}

async function waitForJob(job) {
  let pollDelay = 1000;
  for (;;) {
    if (job.status === 'completed') return job;
    if (job.status === 'failed' || job.status === 'cancelled')
      throw new Error(job.error || `The conversion was ${job.status}.`);
    message.textContent = job.status === 'running'
      ? 'Converting your files…'
      : 'Your conversion is queued…';
    await delay(pollDelay);
    pollDelay = Math.min(5000, Math.round(pollDelay * 1.5));
    const response = await fetch(`/api/conversion-jobs/${job.id}`, { cache: 'no-store' });
    if (!response.ok) throw new Error(await responseError(response));
    job = await response.json();
  }
}

function downloadJob(job) {
  const download = document.createElement('a');
  download.href = `/api/conversion-jobs/${job.id}/download`;
  download.download = '';
  document.body.appendChild(download);
  download.click();
  download.remove();
}

convertBtn.addEventListener('click', async () => {
  if (selectedFiles.length === 0) return;
  convertBtn.disabled = true;
  convertBtn.textContent = 'Uploading…';
  dropzone.setAttribute('aria-busy', 'true');
  message.textContent = 'Uploading files…';
  message.className = 'message';

  const formData = new FormData();
  for (const file of selectedFiles) formData.append('files', file, file.name);

  try {
    const response = await fetch('/api/convert', { method: 'POST', body: formData });
    if (!response.ok) throw new Error(await responseError(response));
    let job = await response.json();
    selectedFiles = [];
    renderFileList();
    job = await waitForJob(job);
    downloadJob(job);
    message.textContent = 'Done. Your converted file is downloading.';
    message.className = 'message ok';
  } catch (error) {
    message.textContent = `Conversion failed: ${error.message}`;
    message.className = 'message err';
  } finally {
    dropzone.removeAttribute('aria-busy');
    convertBtn.disabled = selectedFiles.length === 0;
    if (selectedFiles.length) {
      convertBtn.textContent = selectedFiles.length > 1
        ? `Convert ${selectedFiles.length} files`
        : 'Convert selected file';
    }
  }
});
