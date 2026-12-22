let sending = false, canSend = false;
const transferStatus = message => text('fileTransfer', message);
function updateTransfer(available, message) {
  canSend = available;
  $('pickFiles').disabled = $('pickFolder').disabled = sending || !available;
  if (!sending) {
    transferStatus(!available ? '连接设备后可拖入文件或文件夹' :
      message && message !== '空闲' ? message : '将文件或文件夹拖到这里');
  }
}
const readEntries = async entry => {
  if (!entry) return [];
  if (entry.isFile) {
    const file = await new Promise((resolve, reject) => entry.file(resolve, reject));
    return [{ file, path: entry.fullPath.replace(/^\/+/, '') }];
  }
  if (!entry.isDirectory) return [];
  const reader = entry.createReader();
  const children = [];
  while (true) {
    const batch = await new Promise((resolve, reject) => reader.readEntries(resolve, reject));
    if (!batch.length) break;
    for (const child of batch) children.push(...await readEntries(child));
  }
  return children;
};
const collectDroppedFiles = async event => {
  const items = [...(event.dataTransfer?.items || [])];
  const files = [];
  if (items.length && items[0].webkitGetAsEntry) {
    const entries = items.map(item => item.webkitGetAsEntry());
    for (const entry of entries) files.push(...await readEntries(entry));
    return files;
  }
  return [...(event.dataTransfer?.files || [])].map(file => ({ file, path: file.name }));
};
const sendFiles = async entries => {
  const files = entries.filter(entry => entry.file && entry.file.size >= 0);
  if (!canSend || sending) return notice(sending ? '请等待当前传输完成' : '请先连接设备');
  if (!files.length) return notice('未找到可发送的文件');
  sending = true;
  updateTransfer(canSend);
  const transferId = crypto.randomUUID ? crypto.randomUUID() : `${Date.now()}-${Math.random()}`;
  const totalBytes = files.reduce((sum, entry) => sum + entry.file.size, 0);
  const fileNames = files.map(entry => entry.path);
  transferStatus(`正在准备 ${files.length} 个文件…`);
  try {
    await postJson('/send-batch-start', { transferId, fileCount: files.length, totalBytes, fileNames });
    const directories = new Set();
    for (const entry of files) {
      const parts = entry.path.split('/').filter(Boolean);
      parts.pop();
      let current = '';
      for (const part of parts) {
        current = current ? `${current}/${part}` : part;
        if (!directories.has(current)) {
          directories.add(current);
          await postJson('/send-directory', { transferId, relativePath: current });
        }
      }
    }
    let index = 0;
    for (const entry of files) {
      index++;
      transferStatus(`正在发送 ${index}/${files.length} · ${entry.path}`);
      const query = new URLSearchParams({transferId, relativePath: entry.path, fileName: entry.file.name, fileSize: entry.file.size});
      await request('/send-file?' + query, {method: 'POST', body: entry.file});
    }
    await post('/send-batch-end?transferId=' + encodeURIComponent(transferId));
    notice(`已发送 ${files.length} 个文件`);
  } catch (error) {
    notice('发送失败 · ' + error.message);
  } finally {
    sending = false;
    updateTransfer(canSend);
    refresh();
  }
};
const dropzone = $('dropzone');
document.addEventListener('dragover', event => event.preventDefault());
document.addEventListener('drop', event => event.preventDefault());
dropzone.ondragover = event => {
  event.preventDefault();
  dropzone.classList.toggle('drag', canSend && !sending);
};
dropzone.ondragleave = () => dropzone.classList.remove('drag');
dropzone.ondrop = async event => {
  event.preventDefault();
  dropzone.classList.remove('drag');
  if (!canSend || sending) return notice(sending ? '正在传输' : '请先连接设备');
  try { await sendFiles(await collectDroppedFiles(event)); }
  catch (error) { notice(error.message); }
};
$('pickFiles').onclick = () => $('fileInput').click();
$('pickFolder').onclick = () => $('folderInput').click();
$('fileInput').onchange = $('folderInput').onchange = event => {
  const entries = [...event.target.files].map(file => ({file, path: file.webkitRelativePath || file.name}));
  event.target.value = '';
  sendFiles(entries);
};
