import http from '@/store/http';

export function exportDatabaseBackup() {
  return http.request<any, Blob>(
    '/api/config/database/backup/export',
    'get',
    undefined,
    { responseType: 'blob', timeout: 300000 }
  );
}

export function importDatabaseBackup(
  file: File,
  onUploadProgress?: (percent: number, event: ProgressEvent) => void
) {
  const formData = new FormData();
  formData.append('file', file);

  return http.request<any, any>(
    '/api/config/database/backup/import',
    'post_form',
    formData,
    {
      timeout: 600000,
      onUploadProgress: (event) => {
        if (!onUploadProgress || !event.total) return;
        onUploadProgress(Math.min(99, Math.round((event.loaded / event.total) * 100)), event);
      },
    }
  );
}
