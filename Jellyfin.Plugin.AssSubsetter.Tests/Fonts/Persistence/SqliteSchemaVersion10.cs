namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;

/// <summary>The catalog schema that development builds after v4.2.0.0 created, as SQLite stored it.</summary>
/// <remarks>Upgrade tests start from this text, never from the current model, so a model change without an upgrade step fails them.</remarks>
internal static class SqliteSchemaVersion10
{
    internal const string Sql = """
        CREATE TABLE "deep_evidence_cache" (
            "physical_identity" TEXT NOT NULL,
            "size" INTEGER NOT NULL,
            "modified_utc" TEXT NOT NULL,
            "sha256" BLOB NOT NULL,
            "evidence_key" TEXT NOT NULL,
            "payload_gzip" BLOB NOT NULL,
            CONSTRAINT "PK_deep_evidence_cache" PRIMARY KEY ("physical_identity", "size", "modified_utc", "sha256")
        );
        CREATE TABLE "rename_candidate_state" (
            "singleton_id" INTEGER NOT NULL CONSTRAINT "PK_rename_candidate_state" PRIMARY KEY,
            "generation_id" INTEGER NOT NULL,
            "analysis_batch_id" INTEGER NOT NULL,
            "rule_fingerprint" TEXT NOT NULL,
            "status" INTEGER NOT NULL,
            "operation_request_id" INTEGER NULL,
            "state_json" TEXT NOT NULL,
            CONSTRAINT "ck_rename_candidate_state_1" CHECK (singleton_id = 1)
        );
        CREATE TABLE "scan_generation" (
            "id" INTEGER NOT NULL CONSTRAINT "PK_scan_generation" PRIMARY KEY AUTOINCREMENT,
            "status" INTEGER NOT NULL,
            "created_utc" TEXT NOT NULL,
            "published_utc" TEXT NULL,
            "input_json" TEXT NOT NULL,
            "change_reasons_json" TEXT NOT NULL
        );
        CREATE TABLE "schema_info" (
            "singleton_id" INTEGER NOT NULL CONSTRAINT "PK_schema_info" PRIMARY KEY,
            "published_generation_id" INTEGER NULL,
            CONSTRAINT "ck_schema_info_1" CHECK (singleton_id = 1)
        );
        CREATE TABLE "analysis_batch" (
            "id" INTEGER NOT NULL CONSTRAINT "PK_analysis_batch" PRIMARY KEY AUTOINCREMENT,
            "generation_id" INTEGER NOT NULL,
            "status" INTEGER NOT NULL,
            "evidence_version" INTEGER NOT NULL,
            "started_utc" TEXT NOT NULL,
            "completed_utc" TEXT NULL,
            "candidate_count" INTEGER NOT NULL DEFAULT 0,
            "comparison_count" INTEGER NOT NULL DEFAULT 0,
            "reclaimable_bytes" INTEGER NOT NULL DEFAULT 0,
            "summary_json" TEXT NOT NULL DEFAULT '{}',
            CONSTRAINT "FK_analysis_batch_scan_generation_generation_id" FOREIGN KEY ("generation_id") REFERENCES "scan_generation" ("id") ON DELETE RESTRICT
        );
        CREATE TABLE "font_file" (
            "id" INTEGER NOT NULL CONSTRAINT "PK_font_file" PRIMARY KEY AUTOINCREMENT,
            "generation_id" INTEGER NOT NULL,
            "path" TEXT NOT NULL,
            "normalized_path" TEXT NOT NULL,
            "physical_identity" TEXT NOT NULL,
            "size" INTEGER NOT NULL,
            "modified_utc" TEXT NOT NULL,
            "sha256" BLOB NOT NULL,
            "directory_policy" INTEGER NOT NULL,
            "link_kind" INTEGER NOT NULL,
            "health" INTEGER NOT NULL,
            "error" TEXT NULL,
            CONSTRAINT "FK_font_file_scan_generation_generation_id" FOREIGN KEY ("generation_id") REFERENCES "scan_generation" ("id") ON DELETE CASCADE
        );
        CREATE TABLE "performance_sample" (
            "id" INTEGER NOT NULL CONSTRAINT "PK_performance_sample" PRIMARY KEY AUTOINCREMENT,
            "generation_id" INTEGER NULL,
            "phase" TEXT NOT NULL,
            "duration_ticks" INTEGER NOT NULL,
            "item_count" INTEGER NOT NULL,
            "reused_count" INTEGER NOT NULL,
            "recorded_utc" TEXT NOT NULL,
            CONSTRAINT "FK_performance_sample_scan_generation_generation_id" FOREIGN KEY ("generation_id") REFERENCES "scan_generation" ("id") ON DELETE CASCADE
        );
        CREATE TABLE "operation_request" (
            "id" INTEGER NOT NULL CONSTRAINT "PK_operation_request" PRIMARY KEY AUTOINCREMENT,
            "operation_kind" INTEGER NOT NULL,
            "status" INTEGER NOT NULL,
            "analysis_batch_id" INTEGER NULL,
            "idempotency_key" TEXT NOT NULL,
            "request_json" TEXT NOT NULL,
            "created_utc" TEXT NOT NULL,
            "claimed_utc" TEXT NULL,
            "completed_utc" TEXT NULL,
            "error" TEXT NULL,
            "result_json" TEXT NULL,
            CONSTRAINT "FK_operation_request_analysis_batch_analysis_batch_id" FOREIGN KEY ("analysis_batch_id") REFERENCES "analysis_batch" ("id") ON DELETE RESTRICT
        );
        CREATE TABLE "font_face" (
            "id" INTEGER NOT NULL CONSTRAINT "PK_font_face" PRIMARY KEY AUTOINCREMENT,
            "file_id" INTEGER NOT NULL,
            "face_index" INTEGER NOT NULL,
            "strict_fingerprint" BLOB NOT NULL,
            "family_name" TEXT NOT NULL,
            "style_name" TEXT NOT NULL,
            "weight" INTEGER NOT NULL,
            "width" INTEGER NOT NULL,
            "slant" INTEGER NOT NULL,
            "is_italic" INTEGER NOT NULL,
            "is_fixed_pitch" INTEGER NOT NULL,
            "technology" TEXT NOT NULL,
            "units_per_em" INTEGER NOT NULL,
            "version" TEXT NULL,
            "retention_score" INTEGER NOT NULL,
            "is_runtime_preferred" INTEGER NOT NULL,
            CONSTRAINT "FK_font_face_font_file_file_id" FOREIGN KEY ("file_id") REFERENCES "font_file" ("id") ON DELETE CASCADE
        );
        CREATE TABLE "font_path_alias" (
            "id" INTEGER NOT NULL CONSTRAINT "PK_font_path_alias" PRIMARY KEY AUTOINCREMENT,
            "file_id" INTEGER NOT NULL,
            "path" TEXT NOT NULL,
            "normalized_path" TEXT NOT NULL,
            CONSTRAINT "FK_font_path_alias_font_file_file_id" FOREIGN KEY ("file_id") REFERENCES "font_file" ("id") ON DELETE CASCADE
        );
        CREATE TABLE "rename_candidate" (
            "file_id" INTEGER NOT NULL CONSTRAINT "PK_rename_candidate" PRIMARY KEY,
            "generation_id" INTEGER NOT NULL,
            "physical_identity" TEXT NOT NULL,
            "source_path_key" TEXT NOT NULL,
            "target_path_key" TEXT NOT NULL,
            "source_key" TEXT NOT NULL,
            "old_path" TEXT NOT NULL,
            "new_path" TEXT NOT NULL,
            "category" TEXT NOT NULL,
            "skip_reason" TEXT NULL,
            "item_json" TEXT NOT NULL,
            CONSTRAINT "FK_rename_candidate_font_file_file_id" FOREIGN KEY ("file_id") REFERENCES "font_file" ("id") ON DELETE CASCADE
        );
        CREATE TABLE "maintenance_batch" (
            "id" INTEGER NOT NULL CONSTRAINT "PK_maintenance_batch" PRIMARY KEY AUTOINCREMENT,
            "operation_request_id" INTEGER NOT NULL,
            "operation_kind" INTEGER NOT NULL,
            "status" INTEGER NOT NULL,
            "started_utc" TEXT NOT NULL,
            "completed_utc" TEXT NULL,
            "summary_json" TEXT NOT NULL,
            CONSTRAINT "FK_maintenance_batch_operation_request_operation_request_id" FOREIGN KEY ("operation_request_id") REFERENCES "operation_request" ("id") ON DELETE RESTRICT
        );
        CREATE TABLE "rename_request_item" (
            "id" INTEGER NOT NULL CONSTRAINT "PK_rename_request_item" PRIMARY KEY AUTOINCREMENT,
            "request_id" INTEGER NOT NULL,
            "file_id" INTEGER NOT NULL,
            "generation_id" INTEGER NOT NULL,
            "physical_identity" TEXT NOT NULL,
            "source_key" TEXT NOT NULL,
            "old_path" TEXT NOT NULL,
            "new_path" TEXT NOT NULL,
            "source_path_key" TEXT NOT NULL,
            "target_path_key" TEXT NOT NULL,
            "item_json" TEXT NOT NULL,
            CONSTRAINT "FK_rename_request_item_operation_request_request_id" FOREIGN KEY ("request_id") REFERENCES "operation_request" ("id") ON DELETE CASCADE
        );
        CREATE TABLE "duplicate_group" (
            "id" INTEGER NOT NULL CONSTRAINT "PK_duplicate_group" PRIMARY KEY AUTOINCREMENT,
            "analysis_batch_id" INTEGER NOT NULL,
            "retained_face_id" INTEGER NOT NULL,
            "reclaimable_bytes" INTEGER NOT NULL,
            "evidence_json" TEXT NOT NULL,
            CONSTRAINT "FK_duplicate_group_analysis_batch_analysis_batch_id" FOREIGN KEY ("analysis_batch_id") REFERENCES "analysis_batch" ("id") ON DELETE CASCADE,
            CONSTRAINT "FK_duplicate_group_font_face_retained_face_id" FOREIGN KEY ("retained_face_id") REFERENCES "font_face" ("id") ON DELETE RESTRICT
        );
        CREATE TABLE "face_coverage" (
            "id" INTEGER NOT NULL CONSTRAINT "PK_face_coverage" PRIMARY KEY AUTOINCREMENT,
            "face_id" INTEGER NOT NULL,
            "coverage_kind" INTEGER NOT NULL,
            "compact_value" BLOB NOT NULL,
            CONSTRAINT "FK_face_coverage_font_face_face_id" FOREIGN KEY ("face_id") REFERENCES "font_face" ("id") ON DELETE CASCADE
        );
        CREATE TABLE "face_name" (
            "id" INTEGER NOT NULL CONSTRAINT "PK_face_name" PRIMARY KEY AUTOINCREMENT,
            "face_id" INTEGER NOT NULL,
            "ordinal" INTEGER NOT NULL,
            "name" TEXT NOT NULL,
            "normalized_name" TEXT NOT NULL,
            CONSTRAINT "FK_face_name_font_face_face_id" FOREIGN KEY ("face_id") REFERENCES "font_face" ("id") ON DELETE CASCADE
        );
        CREATE TABLE "face_name_evidence" (
            "face_id" INTEGER NOT NULL CONSTRAINT "PK_face_name_evidence" PRIMARY KEY,
            "names_json" TEXT NOT NULL,
            CONSTRAINT "FK_face_name_evidence_font_face_face_id" FOREIGN KEY ("face_id") REFERENCES "font_face" ("id") ON DELETE CASCADE
        );
        CREATE TABLE "face_table" (
            "id" INTEGER NOT NULL CONSTRAINT "PK_face_table" PRIMARY KEY AUTOINCREMENT,
            "face_id" INTEGER NOT NULL,
            "tag" INTEGER NOT NULL,
            "length" INTEGER NOT NULL,
            "raw_digest" BLOB NOT NULL,
            "semantic_group" INTEGER NOT NULL,
            "semantic_digest" BLOB NOT NULL,
            CONSTRAINT "FK_face_table_font_face_face_id" FOREIGN KEY ("face_id") REFERENCES "font_face" ("id") ON DELETE CASCADE
        );
        CREATE TABLE "font_axis" (
            "id" INTEGER NOT NULL CONSTRAINT "PK_font_axis" PRIMARY KEY AUTOINCREMENT,
            "face_id" INTEGER NOT NULL,
            "tag" INTEGER NOT NULL,
            "minimum_value" REAL NOT NULL,
            "default_value" REAL NOT NULL,
            "maximum_value" REAL NOT NULL,
            "flags" INTEGER NOT NULL,
            "name_id" INTEGER NOT NULL,
            CONSTRAINT "FK_font_axis_font_face_face_id" FOREIGN KEY ("face_id") REFERENCES "font_face" ("id") ON DELETE CASCADE
        );
        CREATE TABLE "font_named_instance" (
            "id" INTEGER NOT NULL CONSTRAINT "PK_font_named_instance" PRIMARY KEY AUTOINCREMENT,
            "face_id" INTEGER NOT NULL,
            "instance_index" INTEGER NOT NULL,
            "subfamily_name" TEXT NOT NULL,
            "full_name" TEXT NOT NULL,
            "post_script_name" TEXT NULL,
            "weight" INTEGER NOT NULL,
            "width" INTEGER NOT NULL,
            "is_italic" INTEGER NOT NULL,
            "coordinates_json" TEXT NOT NULL,
            CONSTRAINT "FK_font_named_instance_font_face_face_id" FOREIGN KEY ("face_id") REFERENCES "font_face" ("id") ON DELETE CASCADE
        );
        CREATE TABLE "font_relation" (
            "id" INTEGER NOT NULL CONSTRAINT "PK_font_relation" PRIMARY KEY AUTOINCREMENT,
            "analysis_batch_id" INTEGER NOT NULL,
            "left_face_id" INTEGER NOT NULL,
            "right_face_id" INTEGER NOT NULL,
            "relationship_kind" INTEGER NOT NULL,
            "replacement_direction" INTEGER NOT NULL,
            "evidence_version" INTEGER NOT NULL,
            "evidence_json" TEXT NOT NULL,
            CONSTRAINT "ck_font_relation_1" CHECK (left_face_id < right_face_id),
            CONSTRAINT "FK_font_relation_analysis_batch_analysis_batch_id" FOREIGN KEY ("analysis_batch_id") REFERENCES "analysis_batch" ("id") ON DELETE CASCADE,
            CONSTRAINT "FK_font_relation_font_face_left_face_id" FOREIGN KEY ("left_face_id") REFERENCES "font_face" ("id") ON DELETE RESTRICT,
            CONSTRAINT "FK_font_relation_font_face_right_face_id" FOREIGN KEY ("right_face_id") REFERENCES "font_face" ("id") ON DELETE RESTRICT
        );
        CREATE TABLE "quarantine_item" (
            "id" INTEGER NOT NULL CONSTRAINT "PK_quarantine_item" PRIMARY KEY AUTOINCREMENT,
            "maintenance_batch_id" INTEGER NOT NULL,
            "file_id" INTEGER NOT NULL,
            "source_path" TEXT NOT NULL,
            "staging_path" TEXT NOT NULL,
            "quarantine_path" TEXT NOT NULL,
            "sha256" BLOB NOT NULL,
            "size" INTEGER NOT NULL,
            "status" INTEGER NOT NULL,
            "quarantined_utc" TEXT NULL,
            "expires_utc" TEXT NULL,
            "restored_utc" TEXT NULL,
            "error" TEXT NULL,
            CONSTRAINT "FK_quarantine_item_maintenance_batch_maintenance_batch_id" FOREIGN KEY ("maintenance_batch_id") REFERENCES "maintenance_batch" ("id") ON DELETE CASCADE
        );
        CREATE TABLE "rename_item" (
            "id" INTEGER NOT NULL CONSTRAINT "PK_rename_item" PRIMARY KEY AUTOINCREMENT,
            "maintenance_batch_id" INTEGER NOT NULL,
            "file_id" INTEGER NOT NULL,
            "old_path" TEXT NOT NULL,
            "new_path" TEXT NOT NULL,
            "sha256" BLOB NOT NULL,
            "status" INTEGER NOT NULL,
            "renamed_utc" TEXT NULL,
            "rolled_back_utc" TEXT NULL,
            "error" TEXT NULL,
            "item_json" TEXT NOT NULL,
            "generation_id" INTEGER NOT NULL,
            "physical_identity" TEXT NOT NULL,
            "source_path_key" TEXT NOT NULL,
            "target_path_key" TEXT NOT NULL,
            "source_key" TEXT NOT NULL,
            "category" TEXT NOT NULL,
            CONSTRAINT "FK_rename_item_maintenance_batch_maintenance_batch_id" FOREIGN KEY ("maintenance_batch_id") REFERENCES "maintenance_batch" ("id") ON DELETE CASCADE
        );
        CREATE TABLE "group_member" (
            "id" INTEGER NOT NULL CONSTRAINT "PK_group_member" PRIMARY KEY AUTOINCREMENT,
            "duplicate_group_id" INTEGER NOT NULL,
            "face_id" INTEGER NOT NULL,
            "file_id" INTEGER NOT NULL,
            "decision" INTEGER NOT NULL,
            "retention_score" INTEGER NOT NULL,
            "score_json" TEXT NOT NULL,
            "reason" TEXT NOT NULL,
            CONSTRAINT "FK_group_member_duplicate_group_duplicate_group_id" FOREIGN KEY ("duplicate_group_id") REFERENCES "duplicate_group" ("id") ON DELETE CASCADE,
            CONSTRAINT "FK_group_member_font_face_face_id" FOREIGN KEY ("face_id") REFERENCES "font_face" ("id") ON DELETE RESTRICT,
            CONSTRAINT "FK_group_member_font_file_file_id" FOREIGN KEY ("file_id") REFERENCES "font_file" ("id") ON DELETE RESTRICT
        );
        CREATE INDEX "ix_analysis_batch_generation" ON "analysis_batch" ("generation_id");
        CREATE INDEX "ix_analysis_batch_status" ON "analysis_batch" ("status", "completed_utc");
        CREATE INDEX "IX_duplicate_group_analysis_batch_id" ON "duplicate_group" ("analysis_batch_id");
        CREATE INDEX "ix_duplicate_group_retained_face" ON "duplicate_group" ("retained_face_id");
        CREATE UNIQUE INDEX "IX_face_coverage_face_id_coverage_kind" ON "face_coverage" ("face_id", "coverage_kind");
        CREATE UNIQUE INDEX "IX_face_name_face_id_ordinal" ON "face_name" ("face_id", "ordinal");
        CREATE INDEX "ix_face_name_normalized" ON "face_name" ("normalized_name");
        CREATE UNIQUE INDEX "IX_face_table_face_id_tag" ON "face_table" ("face_id", "tag");
        CREATE UNIQUE INDEX "IX_font_axis_face_id_tag" ON "font_axis" ("face_id", "tag");
        CREATE UNIQUE INDEX "IX_font_face_file_id_face_index" ON "font_face" ("file_id", "face_index");
        CREATE INDEX "ix_font_face_strict_fingerprint" ON "font_face" ("strict_fingerprint");
        CREATE INDEX "ix_font_file_generation" ON "font_file" ("generation_id");
        CREATE UNIQUE INDEX "IX_font_file_generation_id_normalized_path" ON "font_file" ("generation_id", "normalized_path");
        CREATE INDEX "ix_font_file_physical_identity" ON "font_file" ("physical_identity", "size", "modified_utc");
        CREATE INDEX "ix_font_file_sha256" ON "font_file" ("sha256");
        CREATE UNIQUE INDEX "IX_font_named_instance_face_id_instance_index" ON "font_named_instance" ("face_id", "instance_index");
        CREATE UNIQUE INDEX "IX_font_path_alias_file_id_normalized_path" ON "font_path_alias" ("file_id", "normalized_path");
        CREATE INDEX "ix_font_path_alias_normalized" ON "font_path_alias" ("normalized_path");
        CREATE UNIQUE INDEX "IX_font_relation_analysis_batch_id_left_face_id_right_face_id" ON "font_relation" ("analysis_batch_id", "left_face_id", "right_face_id");
        CREATE INDEX "ix_font_relation_kind" ON "font_relation" ("analysis_batch_id", "relationship_kind");
        CREATE INDEX "ix_font_relation_left_face" ON "font_relation" ("left_face_id");
        CREATE INDEX "ix_font_relation_right_face" ON "font_relation" ("right_face_id");
        CREATE UNIQUE INDEX "IX_group_member_duplicate_group_id_face_id" ON "group_member" ("duplicate_group_id", "face_id");
        CREATE INDEX "ix_group_member_face" ON "group_member" ("face_id");
        CREATE INDEX "ix_group_member_file" ON "group_member" ("file_id");
        CREATE UNIQUE INDEX "IX_maintenance_batch_operation_request_id" ON "maintenance_batch" ("operation_request_id");
        CREATE INDEX "IX_operation_request_analysis_batch_id" ON "operation_request" ("analysis_batch_id");
        CREATE UNIQUE INDEX "IX_operation_request_idempotency_key" ON "operation_request" ("idempotency_key");
        CREATE INDEX "ix_operation_request_status" ON "operation_request" ("operation_kind", "status", "created_utc");
        CREATE INDEX "ix_performance_sample_generation" ON "performance_sample" ("generation_id");
        CREATE INDEX "ix_quarantine_item_expiry" ON "quarantine_item" ("status", "expires_utc");
        CREATE UNIQUE INDEX "IX_quarantine_item_maintenance_batch_id_file_id" ON "quarantine_item" ("maintenance_batch_id", "file_id");
        CREATE INDEX "ix_rename_candidate_category_path" ON "rename_candidate" ("category", "old_path", "source_key");
        CREATE INDEX "ix_rename_candidate_new_path" ON "rename_candidate" ("new_path");
        CREATE INDEX "ix_rename_candidate_old_path" ON "rename_candidate" ("old_path");
        CREATE INDEX "ix_rename_candidate_source" ON "rename_candidate" ("source_key");
        CREATE INDEX "ix_rename_item_category_path" ON "rename_item" ("category", "old_path", "source_key");
        CREATE INDEX "ix_rename_item_file" ON "rename_item" ("file_id");
        CREATE UNIQUE INDEX "IX_rename_item_maintenance_batch_id_file_id" ON "rename_item" ("maintenance_batch_id", "file_id");
        CREATE INDEX "ix_rename_item_source" ON "rename_item" ("source_key", "maintenance_batch_id" DESC);
        CREATE INDEX "ix_rename_request_item_identity" ON "rename_request_item" ("physical_identity", "request_id");
        CREATE UNIQUE INDEX "IX_rename_request_item_request_id_file_id" ON "rename_request_item" ("request_id", "file_id");
        CREATE INDEX "ix_rename_request_item_source" ON "rename_request_item" ("source_key", "request_id" DESC);
        CREATE INDEX "ix_rename_request_item_source_path" ON "rename_request_item" ("source_path_key", "request_id");
        CREATE INDEX "ix_rename_request_item_target_path" ON "rename_request_item" ("target_path_key", "request_id");
        """;
}
