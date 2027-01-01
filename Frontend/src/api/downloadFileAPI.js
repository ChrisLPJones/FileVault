import { api } from "./api";

// Fetch one stored file as a Blob (used for downloads and previews)
// An AbortSignal cancels the request (moving on to another file in the viewer)
export const fetchFileBlob = async (fileId, signal) => {
    const response = await api.get(`/download/${encodeURIComponent(fileId)}`, {
        responseType: "blob",
        signal,
    });
    return response.data;
};

const saveBlob = (blob, fileName) => {
    const downloadUrl = URL.createObjectURL(blob);
    const link = document.createElement("a");
    link.href = downloadUrl;
    link.download = fileName;
    document.body.appendChild(link);
    link.click();
    link.remove();
    URL.revokeObjectURL(downloadUrl);
};

// A refused blob request has its JSON error (e.g. too many downloads at once) as a Blob too: read
// it back so the message can be shown
const readBlobError = async (err) => {
    if (!(err.response?.data instanceof Blob)) return;
    try {
        err.response.data = JSON.parse(await err.response.data.text());
    } catch {
        // Not JSON: keep what came
    }
};

// One file downloads as-is; several items or any folder download as a single zip
export const downloadFile = async (files) => {
    if (files.length === 0) return;

    if (files.length === 1 && !files[0].isDirectory) {
        const blob = await fetchFileBlob(files[0]._id).catch(async (err) => {
            await readBlobError(err);
            throw err;
        });
        saveBlob(blob, files[0].name);
        return;
    }

    let response;
    try {
        response = await api.post(
            "/download/zip",
            { ids: files.map((file) => file._id) },
            { responseType: "blob" }
        );
    } catch (err) {
        await readBlobError(err);
        throw err;
    }
    const zipName =
        files.length === 1 ? `${files[0].name}.zip` : "FileVault.zip";
    saveBlob(response.data, zipName);
};
