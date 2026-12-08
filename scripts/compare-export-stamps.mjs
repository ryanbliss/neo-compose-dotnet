import { readFileSync } from "node:fs";

// Export record timestamps can change on a seed refresh. Keep timestamps in
// authored payloads (including fields named createdAt or updatedAt) intact.
function withoutRecordStamps(json) {
  const project = JSON.parse(json);
  function maskStamps(record) {
    for (const stamp of ["createdAt", "updatedAt"]) {
      if (typeof record[stamp] === "number") record[stamp] = 0;
    }
  }

  if (project.project) maskStamps(project.project);
  for (const [table, records] of Object.entries(project)) {
    if (["project", "metadata", "localization", "partitions"].includes(table)) continue;
    for (const [id, record] of Object.entries(records)) {
      if (record?.id === id) maskStamps(record);
    }
  }
  return JSON.stringify(project);
}

const committed = withoutRecordStamps(readFileSync(0, "utf8"));
const exported = withoutRecordStamps(readFileSync(process.argv[2], "utf8"));
process.exitCode = committed === exported ? 0 : 1;
