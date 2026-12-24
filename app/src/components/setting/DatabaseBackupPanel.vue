<template>
  <a-card class="backup-panel" :bordered="false" :loading="statusLoading">
    <div class="backup-header">
      <div class="backup-heading">
        <span class="backup-heading-icon">备</span>
        <div>
          <div class="backup-title">数据备份与恢复</div>
          <div class="backup-description">重装前导出完整数据库，重装后导入即可恢复账号、关注、作品记录和配置</div>
        </div>
      </div>
      <a-space class="backup-actions" wrap>
        <a-button type="primary" :loading="exporting" :disabled="!canFileBackup || importing" @click="exportBackup">
          {{ exporting ? '正在生成备份...' : '导出数据库备份' }}
        </a-button>
        <a-button danger :loading="importing" :disabled="!canFileBackup || exporting || restarting" @click="pickFile">
          {{ importing ? '正在上传并恢复...' : '导入备份并恢复' }}
        </a-button>
      </a-space>
    </div>

    <a-alert
      v-if="!canFileBackup"
      class="backup-alert"
      type="warning"
      show-icon
      message="当前使用外部数据库，不支持在这里直接覆盖 SQLite 文件"
      description="请使用 MySQL/PostgreSQL 自带的 dump、备份点或云数据库备份恢复；本页面的导出导入仅适用于默认 SQLite 数据库。"
    />

    <template v-else>
      <div v-if="selectedFile" class="selected-file">
        <div class="file-info">
          <span class="file-icon">DB</span>
          <div>
            <strong>{{ selectedFile.name }}</strong>
            <small>{{ formatFileSize(selectedFile.size) }} · 导入前会校验文件完整性和业务表</small>
          </div>
        </div>
        <a-button type="link" :disabled="importing" @click="clearSelectedFile">重新选择</a-button>
      </div>

      <a-progress
        v-if="uploadProgress > 0 && importing"
        class="upload-progress"
        :percent="uploadProgress"
        status="active"
      />

      <a-alert
        v-if="restarting"
        class="backup-alert"
        type="success"
        show-icon
        message="备份已导入，服务正在自动重启"
        description="请等待约 10–30 秒后刷新页面。重启期间不要重复导入或关闭容器；旧数据库已在服务器数据库目录保留为 pre-restore 文件。"
      />

      <div class="backup-notes">
        <div class="backup-note">
          <strong>备份内容</strong>
          <span>包含登录账号、Cookie、关注/收藏、作品与同步记录、统计、系统配置等全部 SQLite 业务数据。</span>
        </div>
        <div class="backup-note">
          <strong>不包含媒体文件</strong>
          <span>已下载的视频、图片和音频位于独立媒体目录；只要挂载目录未删除，重装容器不会丢失这些文件。</span>
        </div>
        <div class="backup-note danger">
          <strong>导入会覆盖当前数据</strong>
          <span>系统会先暂停同步任务、校验备份，并把当前数据库保留为回滚副本，然后替换并自动重启。</span>
        </div>
      </div>

      <input
        ref="fileInputRef"
        class="hidden-file-input"
        type="file"
        accept=".sqlite,.sqlite3,.db,application/x-sqlite3"
        @change="onFileChange"
      >
    </template>
  </a-card>
</template>

<script lang="ts" setup>
import { computed, onMounted, ref } from 'vue';
import { message, Modal } from 'ant-design-vue';
import { useApiStore } from '@/store';
import { exportDatabaseBackup, importDatabaseBackup } from '@/utils/databaseBackup';

const statusLoading = ref(false);
const exporting = ref(false);
const importing = ref(false);
const restarting = ref(false);
const uploadProgress = ref(0);
const selectedFile = ref<File | null>(null);
const fileInputRef = ref<HTMLInputElement | null>(null);
const status = ref({ dbType: 'Sqlite', isExternal: false });

const canFileBackup = computed(() => {
  const dbType = String(status.value.dbType || 'Sqlite').toLowerCase();
  return dbType === 'sqlite' && !status.value.isExternal;
});

const loadStatus = async () => {
  statusLoading.value = true;
  try {
    const response = await useApiStore().GetDatabaseStatus();
    if (response.code === 0 && response.data) {
      status.value.dbType = response.data.dbType || 'Sqlite';
      status.value.isExternal = Boolean(response.data.isExternal);
    }
  } catch {
    // 状态加载失败时保留默认 SQLite；导出/导入接口仍会做最终类型校验。
  } finally {
    statusLoading.value = false;
  }
};

const formatFileSize = (size: number) => {
  if (!size) return '0 B';
  const units = ['B', 'KB', 'MB', 'GB'];
  const index = Math.min(units.length - 1, Math.floor(Math.log(size) / Math.log(1024)));
  return `${(size / 1024 ** index).toFixed(index === 0 ? 0 : 1)} ${units[index]}`;
};

const saveBlob = (blob: Blob) => {
  const url = URL.createObjectURL(blob);
  const anchor = document.createElement('a');
  const stamp = new Date();
  const pad = (value: number) => String(value).padStart(2, '0');
  anchor.href = url;
  anchor.download = `dysync-full-backup-${stamp.getFullYear()}${pad(stamp.getMonth() + 1)}${pad(stamp.getDate())}-${pad(stamp.getHours())}${pad(stamp.getMinutes())}${pad(stamp.getSeconds())}.sqlite`;
  anchor.click();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
};

const readBlobError = async (blob: Blob) => {
  try {
    const text = await blob.text();
    const parsed = JSON.parse(text);
    return parsed?.message || '';
  } catch {
    return '';
  }
};

const exportBackup = async () => {
  if (exporting.value || importing.value) return;
  exporting.value = true;
  try {
    const blob = await exportDatabaseBackup();
    if (blob instanceof Blob && blob.type.includes('application/json')) {
      const errorMessage = await readBlobError(blob);
      throw new Error(errorMessage || '导出失败');
    }
    if (!(blob instanceof Blob) || blob.size === 0) {
      throw new Error('导出的备份文件为空');
    }
    saveBlob(blob);
    message.success('数据库备份已开始下载');
  } catch (error: any) {
    message.error(error?.message || '导出数据库备份失败，请查看服务端日志');
  } finally {
    exporting.value = false;
  }
};

const pickFile = () => {
  fileInputRef.value?.click();
};

const clearSelectedFile = () => {
  selectedFile.value = null;
  uploadProgress.value = 0;
  if (fileInputRef.value) fileInputRef.value.value = '';
};

const onFileChange = (event: Event) => {
  const input = event.target as HTMLInputElement;
  const file = input.files?.[0] || null;
  if (!file) return;

  const lowerName = file.name.toLowerCase();
  if (!/\.(sqlite|sqlite3|db)$/.test(lowerName) && file.size > 0) {
    message.warning('请选择 .sqlite、.sqlite3 或 .db 格式的数据库备份文件');
    input.value = '';
    return;
  }

  selectedFile.value = file;
  Modal.confirm({
    title: '确认导入数据库备份？',
    content: `将使用「${file.name}」覆盖当前全部业务数据。系统会自动暂停同步、校验备份，并在数据库目录保留当前库回滚副本，导入成功后服务自动重启。`,
    okText: '确认覆盖并重启',
    okType: 'danger',
    cancelText: '取消',
    maskClosable: false,
    onOk: () => doImport(file),
    onCancel: () => clearSelectedFile(),
  });
};

const doImport = async (file: File) => {
  if (importing.value) return;
  importing.value = true;
  uploadProgress.value = 1;
  try {
    const response = await importDatabaseBackup(file, (percent) => {
      uploadProgress.value = percent;
    });
    if (response?.code !== 0) {
      throw new Error(response?.message || '导入失败');
    }
    uploadProgress.value = 100;
    restarting.value = true;
    message.success(response?.message || '数据库导入成功，服务即将重启');
    clearSelectedFile();
  } catch (error: any) {
    uploadProgress.value = 0;
    const serverMessage = error?.response?.data?.message || error?.message;
    message.error(serverMessage || '导入数据库备份失败，当前数据库未被替换');
  } finally {
    importing.value = false;
  }
};

onMounted(loadStatus);
</script>

<style scoped>
.backup-panel {
  margin-top: 14px;
  border-radius: 14px;
  box-shadow: 0 8px 28px rgba(31, 45, 61, 0.06);
}
.backup-header {
  display: flex;
  align-items: flex-start;
  justify-content: space-between;
  gap: 18px;
  flex-wrap: wrap;
}
.backup-heading {
  display: flex;
  align-items: center;
  gap: 13px;
  min-width: 0;
}
.backup-heading-icon {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 42px;
  height: 42px;
  border-radius: 12px;
  background: linear-gradient(135deg, #13b886, #0e9f76);
  color: #fff;
  font-size: 15px;
  font-weight: 800;
  letter-spacing: -0.5px;
  box-shadow: 0 8px 18px rgba(19, 184, 134, 0.22);
}
.backup-title {
  color: #172033;
  font-size: 17px;
  font-weight: 750;
  line-height: 1.35;
}
.backup-description {
  margin-top: 3px;
  color: #818b99;
  font-size: 12px;
}
.backup-actions {
  margin-left: auto;
}
.backup-alert {
  margin-top: 16px;
  border-radius: 10px;
}
.selected-file {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  margin-top: 16px;
  padding: 12px 14px;
  border: 1px solid #dfe7f0;
  border-radius: 11px;
  background: #f8fafc;
}
.file-info {
  display: flex;
  align-items: center;
  gap: 11px;
  min-width: 0;
}
.file-icon {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 38px;
  height: 38px;
  flex: 0 0 38px;
  border-radius: 10px;
  background: #e7f7f1;
  color: #0e9f76;
  font-size: 12px;
  font-weight: 800;
}
.file-info strong {
  display: block;
  max-width: min(520px, 62vw);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  color: #263247;
  font-size: 13px;
}
.file-info small {
  display: block;
  margin-top: 3px;
  color: #8a94a6;
  font-size: 11px;
}
.upload-progress {
  margin-top: 14px;
}
.backup-notes {
  display: grid;
  grid-template-columns: repeat(3, 1fr);
  gap: 12px;
  margin-top: 16px;
}
.backup-note {
  display: flex;
  flex-direction: column;
  gap: 5px;
  padding: 13px 14px;
  border: 1px solid #e8edf3;
  border-radius: 11px;
  background: #fbfcfe;
}
.backup-note strong {
  color: #334057;
  font-size: 13px;
}
.backup-note span {
  color: #8590a2;
  font-size: 12px;
  line-height: 1.65;
}
.backup-note.danger {
  border-color: #ffe1de;
  background: #fff8f7;
}
.backup-note.danger strong {
  color: #cf4438;
}
.hidden-file-input {
  display: none;
}
html.dark-mode .backup-panel {
  background: #202037;
  box-shadow: none;
}
html.dark-mode .backup-title,
html.dark-mode .file-info strong,
html.dark-mode .backup-note strong {
  color: #e8e9ef;
}
html.dark-mode .backup-description,
html.dark-mode .file-info small,
html.dark-mode .backup-note span {
  color: #a5a8bb;
}
html.dark-mode .selected-file,
html.dark-mode .backup-note {
  border-color: #34364c;
  background: #26283f;
}
html.dark-mode .file-icon {
  background: rgba(19, 184, 134, 0.16);
}
@media (max-width: 900px) {
  .backup-notes {
    grid-template-columns: 1fr;
  }
  .backup-actions {
    margin-left: 0;
  }
}
</style>
