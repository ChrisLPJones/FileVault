import { api } from "./api";

// Reloads wait for each other, so one that hangs must end. Long enough for a big list on a slow line.
const TIMEOUT_MS = 120_000;

export const getAllFilesAPI = async () => {
  return api.get("/files", { timeout: TIMEOUT_MS });
};
