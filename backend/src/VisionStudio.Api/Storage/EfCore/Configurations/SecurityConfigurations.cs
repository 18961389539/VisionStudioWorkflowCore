using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using VisionStudio.Api.Storage.EfCore.Entities;

namespace VisionStudio.Api.Storage.EfCore.Configurations;

internal sealed class SecurityUserConfiguration : IEntityTypeConfiguration<SecurityUserEntity>
{
    public void Configure(EntityTypeBuilder<SecurityUserEntity> b)
    {
        b.ToTable("security_users", table => table.HasCheckConstraint(
            // 2026-12-18 权限细化：7 角色（含遗留 Engineer）。字符串必须与迁移 v44 的
            // 重建表 CHECK 逐字一致，EfCoreSchemaParityTests 会比较 CHECK 表达式。
            "ck_security_users_role",
            "role IN ('Operator','ProcessEngineer','VisionEngineer','DeviceEngineer','Engineer','Administrator','Auditor')"));
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("id");
        b.Property(x => x.Username).HasColumnName("username");
        b.Property(x => x.NormalizedUsername).HasColumnName("normalized_username");
        b.Property(x => x.DisplayName).HasColumnName("display_name");
        b.Property(x => x.Role).HasColumnName("role");
        b.Property(x => x.Enabled).HasColumnName("enabled").HasConversion<int>();
        b.Property(x => x.PasswordSalt).HasColumnName("password_salt");
        b.Property(x => x.PasswordHash).HasColumnName("password_hash");
        b.Property(x => x.PasswordIterations).HasColumnName("password_iterations");
        b.Property(x => x.CreatedAt).HasColumnName("created_at");
        b.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        b.Property(x => x.LastLoginAt).HasColumnName("last_login_at");
        b.Property(x => x.PasswordChangedAt).HasColumnName("password_changed_at");
        b.Property(x => x.FailedAttempts).HasColumnName("failed_attempts").HasDefaultValue(0);
        b.Property(x => x.LockedUntil).HasColumnName("locked_until");

        b.HasIndex(x => x.NormalizedUsername).IsUnique();
        b.HasIndex(x => new { x.Role, x.Enabled }).HasDatabaseName("ix_security_users_role");
    }
}

internal sealed class SecuritySessionConfiguration : IEntityTypeConfiguration<SecuritySessionEntity>
{
    public void Configure(EntityTypeBuilder<SecuritySessionEntity> b)
    {
        b.ToTable("security_sessions");
        b.HasKey(x => x.TokenHash);
        b.Property(x => x.TokenHash).HasColumnName("token_hash");
        b.Property(x => x.UserId).HasColumnName("user_id");
        b.Property(x => x.CreatedAt).HasColumnName("created_at");
        b.Property(x => x.ExpiresAt).HasColumnName("expires_at");
        b.Property(x => x.LastSeenAt).HasColumnName("last_seen_at");
        b.Property(x => x.RevokedAt).HasColumnName("revoked_at");

        b.HasOne<SecurityUserEntity>()
            .WithMany()
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        b.HasIndex(x => new { x.UserId, x.ExpiresAt }).HasDatabaseName("ix_security_sessions_user").IsDescending(false, true);
        b.HasIndex(x => new { x.ExpiresAt, x.RevokedAt }).HasDatabaseName("ix_security_sessions_expiry");
    }
}

internal sealed class SecurityServiceTokenConfiguration : IEntityTypeConfiguration<SecurityServiceTokenEntity>
{
    public void Configure(EntityTypeBuilder<SecurityServiceTokenEntity> b)
    {
        b.ToTable("security_service_tokens");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("id");
        b.Property(x => x.Name).HasColumnName("name").UseCollation("NOCASE");
        b.Property(x => x.TokenHash).HasColumnName("token_hash");
        b.Property(x => x.Prefix).HasColumnName("prefix");
        b.Property(x => x.Scopes).HasColumnName("scopes");
        b.Property(x => x.CreatedAt).HasColumnName("created_at");
        b.Property(x => x.CreatedBy).HasColumnName("created_by");
        b.Property(x => x.ExpiresAt).HasColumnName("expires_at");
        b.Property(x => x.LastUsedAt).HasColumnName("last_used_at");
        b.Property(x => x.RevokedAt).HasColumnName("revoked_at");

        b.HasIndex(x => x.Name).IsUnique();
        b.HasIndex(x => x.TokenHash).IsUnique();
        b.HasIndex(x => x.CreatedAt).HasDatabaseName("ix_security_service_tokens_created").IsDescending();
        b.HasIndex(x => x.Prefix).HasDatabaseName("ix_security_service_tokens_prefix");
    }
}

internal sealed class AuditEventConfiguration : IEntityTypeConfiguration<AuditEventEntity>
{
    public void Configure(EntityTypeBuilder<AuditEventEntity> b)
    {
        b.ToTable("audit_events");
        b.HasKey(x => x.Seq);
        b.Property(x => x.Seq).HasColumnName("seq").ValueGeneratedOnAdd();
        b.Property(x => x.At).HasColumnName("at");
        b.Property(x => x.UserId).HasColumnName("user_id");
        b.Property(x => x.Username).HasColumnName("username");
        b.Property(x => x.Role).HasColumnName("role");
        b.Property(x => x.Action).HasColumnName("action");
        b.Property(x => x.Resource).HasColumnName("resource");
        b.Property(x => x.Method).HasColumnName("method");
        b.Property(x => x.Path).HasColumnName("path");
        b.Property(x => x.StatusCode).HasColumnName("status_code");
        b.Property(x => x.Success).HasColumnName("success").HasConversion<int>();
        b.Property(x => x.Target).HasColumnName("target");
        b.Property(x => x.CorrelationId).HasColumnName("correlation_id");
        b.Property(x => x.ClientIp).HasColumnName("client_ip");
        b.Property(x => x.PrevHash).HasColumnName("prev_hash");
        b.Property(x => x.Hash).HasColumnName("hash");
        b.Property(x => x.DeviceId).HasColumnName("device_id");
        b.Property(x => x.DeviceName).HasColumnName("device_name");
        b.Property(x => x.ServiceTokenId).HasColumnName("service_token_id");
        b.Property(x => x.ApiVersion).HasColumnName("api_version");
        b.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key");
        b.Property(x => x.HashVersion).HasColumnName("hash_version").HasDefaultValue(1);

        b.HasIndex(x => x.At).HasDatabaseName("ix_audit_events_at").IsDescending();
        b.HasIndex(x => new { x.Username, x.At }).HasDatabaseName("ix_audit_events_user_at").IsDescending(false, true);
        b.HasIndex(x => new { x.Action, x.At }).HasDatabaseName("ix_audit_events_action_at").IsDescending(false, true);
    }
}

internal sealed class CriticalActionApprovalConfiguration : IEntityTypeConfiguration<CriticalActionApprovalEntity>
{
    public void Configure(EntityTypeBuilder<CriticalActionApprovalEntity> b)
    {
        b.ToTable("critical_action_approvals", table => table.HasCheckConstraint(
            "ck_critical_action_approvals_status",
            "status IN ('Pending','Approved','Rejected','Consumed','Expired')"));
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("id");
        b.Property(x => x.ActionId).HasColumnName("action_id");
        b.Property(x => x.Target).HasColumnName("target");
        b.Property(x => x.PayloadSha256).HasColumnName("payload_sha256");
        b.Property(x => x.Summary).HasColumnName("summary");
        b.Property(x => x.RequestedBy).HasColumnName("requested_by");
        b.Property(x => x.RequestedByUserId).HasColumnName("requested_by_user_id");
        b.Property(x => x.RequestedAt).HasColumnName("requested_at");
        b.Property(x => x.Status).HasColumnName("status");
        b.Property(x => x.DecidedBy).HasColumnName("decided_by");
        b.Property(x => x.DecidedAt).HasColumnName("decided_at");
        b.Property(x => x.Note).HasColumnName("note");
        b.Property(x => x.ConsumedBy).HasColumnName("consumed_by");
        b.Property(x => x.ConsumedAt).HasColumnName("consumed_at");

        b.HasIndex(x => new { x.Status, x.RequestedAt }).HasDatabaseName("ix_critical_action_approvals_status_requested_at");
        b.HasIndex(x => x.ActionId).HasDatabaseName("ix_critical_action_approvals_action_id");
        // 幂等申请：同一请求者对同一动作+载荷只允许存在一张 Pending 单（部分唯一索引，
        // 状态离开 Pending 后约束自动让位）。filter 文本与迁移 v44 必须一致（parity 比较 /filter）。
        b.HasIndex(x => new { x.ActionId, x.Target, x.PayloadSha256, x.RequestedBy })
            .IsUnique()
            .HasDatabaseName("ux_critical_action_approvals_pending")
            .HasFilter("status = 'Pending'");
    }
}

internal sealed class IdempotencyRecordConfiguration : IEntityTypeConfiguration<IdempotencyRecordEntity>
{
    public void Configure(EntityTypeBuilder<IdempotencyRecordEntity> b)
    {
        b.ToTable("idempotency_records");
        b.HasKey(x => new { x.Scope, x.IdempotencyKey });
        b.Property(x => x.Scope).HasColumnName("scope");
        b.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key");
        b.Property(x => x.ActorId).HasColumnName("actor_id");
        b.Property(x => x.RequestSha256).HasColumnName("request_sha256");
        b.Property(x => x.Status).HasColumnName("status");
        b.Property(x => x.ResponseStatus).HasColumnName("response_status");
        b.Property(x => x.ResponseContentType).HasColumnName("response_content_type");
        b.Property(x => x.ResponseBody).HasColumnName("response_body");
        b.Property(x => x.CorrelationId).HasColumnName("correlation_id");
        b.Property(x => x.CreatedAt).HasColumnName("created_at");
        b.Property(x => x.ExpiresAt).HasColumnName("expires_at");

        b.HasIndex(x => x.ExpiresAt).HasDatabaseName("ix_idempotency_records_expires_at");
    }
}

internal sealed class ApiTaskConfiguration : IEntityTypeConfiguration<ApiTaskEntity>
{
    public void Configure(EntityTypeBuilder<ApiTaskEntity> b)
    {
        b.ToTable("api_tasks");
        b.HasKey(x => x.TaskId);
        b.Property(x => x.TaskId).HasColumnName("task_id");
        b.Property(x => x.TaskType).HasColumnName("task_type");
        b.Property(x => x.Status).HasColumnName("status");
        b.Property(x => x.Progress).HasColumnName("progress");
        b.Property(x => x.Message).HasColumnName("message");
        b.Property(x => x.Target).HasColumnName("target");
        b.Property(x => x.CorrelationId).HasColumnName("correlation_id");
        b.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key");
        b.Property(x => x.Actor).HasColumnName("actor");
        b.Property(x => x.DeviceId).HasColumnName("device_id");
        b.Property(x => x.ResultJson).HasColumnName("result_json");
        b.Property(x => x.ErrorCode).HasColumnName("error_code");
        b.Property(x => x.ErrorDetail).HasColumnName("error_detail");
        b.Property(x => x.CreatedAt).HasColumnName("created_at");
        b.Property(x => x.StartedAt).HasColumnName("started_at");
        b.Property(x => x.CompletedAt).HasColumnName("completed_at");
        b.Property(x => x.UpdatedAt).HasColumnName("updated_at");

        b.HasIndex(x => x.CreatedAt).HasDatabaseName("ix_api_tasks_created_at").IsDescending();
        b.HasIndex(x => new { x.Status, x.CreatedAt }).HasDatabaseName("ix_api_tasks_status_created").IsDescending(false, true);
        b.HasIndex(x => x.CorrelationId).HasDatabaseName("ix_api_tasks_correlation");
    }
}
