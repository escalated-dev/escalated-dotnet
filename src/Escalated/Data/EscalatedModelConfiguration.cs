using Escalated.Models;
using Escalated.Models.Newsletter;
using Microsoft.EntityFrameworkCore;

namespace Escalated.Data;

/// <summary>Shared Fluent API for <see cref="EscalatedDbContext"/> and EF design-time snapshots/migrations.</summary>
public static class EscalatedModelConfiguration
{
    public static void Configure(ModelBuilder modelBuilder)
    {
        // Table names with prefix
        const string prefix = "escalated_";

        modelBuilder.Entity<Ticket>().HasIndex(t => new { t.AccountType, t.AccountId });
        modelBuilder.Entity<SlaPolicy>().HasIndex(p => new { p.DepartmentId, p.TicketType });
        modelBuilder.Entity<SlaPolicy>().HasOne<Department>().WithMany().HasForeignKey(p => p.DepartmentId).OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<DepartmentAgent>(e =>
        {
            e.ToTable($"{prefix}department_agent");
            e.HasKey(x => new { x.DepartmentId, x.AgentId });
            e.Property(x => x.AgentId).HasMaxLength(255);
            e.HasOne(x => x.Department).WithMany().HasForeignKey(x => x.DepartmentId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Ticket>(e =>
        {
            e.ToTable($"{prefix}tickets");
            e.HasIndex(t => t.Reference).IsUnique();
            e.HasIndex(t => t.Status);
            e.HasIndex(t => t.Priority);
            e.HasIndex(t => t.AssignedTo);
            e.HasIndex(t => t.DepartmentId);
            e.HasIndex(t => t.GuestToken);
            e.HasIndex(t => t.GuestAccessHash);
            e.HasIndex(t => t.GuestEmail);
            e.HasIndex(t => t.ContactId);
            e.HasIndex(t => new { t.RequesterType, t.RequesterId });
            e.HasIndex(t => t.CreatedAt);
            e.HasQueryFilter(t => t.DeletedAt == null);

            e.HasOne(t => t.Department).WithMany(d => d.Tickets).HasForeignKey(t => t.DepartmentId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(t => t.SlaPolicy).WithMany(s => s.Tickets).HasForeignKey(t => t.SlaPolicyId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(t => t.MergedIntoTicket).WithMany().HasForeignKey(t => t.MergedIntoId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(t => t.Replies).WithOne(r => r.Ticket).HasForeignKey(r => r.TicketId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(t => t.Activities).WithOne(a => a.Ticket).HasForeignKey(a => a.TicketId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(t => t.SideConversations).WithOne(s => s.Ticket).HasForeignKey(s => s.TicketId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(t => t.LinksAsParent).WithOne(l => l.ParentTicket).HasForeignKey(l => l.ParentTicketId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(t => t.LinksAsChild).WithOne(l => l.ChildTicket).HasForeignKey(l => l.ChildTicketId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(t => t.SatisfactionRating).WithOne(r => r.Ticket).HasForeignKey<SatisfactionRating>(r => r.TicketId);
            e.HasOne(t => t.Contact).WithMany().HasForeignKey(t => t.ContactId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<Contact>(e =>
        {
            e.ToTable($"{prefix}contacts");
            e.HasIndex(c => c.Email).IsUnique();
            e.HasIndex(c => c.UserId);
            e.HasIndex(c => c.MarketingOptOutAt);
        });

        modelBuilder.Entity<Reply>(e =>
        {
            e.ToTable($"{prefix}replies");
            e.HasIndex(r => r.TicketId);
            e.HasIndex(r => r.MessageId);
            e.HasQueryFilter(r => r.DeletedAt == null);
        });

        modelBuilder.Entity<Mention>(e =>
        {
            e.ToTable($"{prefix}mentions");
            e.HasIndex(m => new { m.ReplyId, m.UserId }).IsUnique();
            e.HasIndex(m => m.UserId);
            e.HasOne(m => m.Reply).WithMany().HasForeignKey(m => m.ReplyId).OnDelete(DeleteBehavior.Cascade);
        });

        // The agent panel's data (ADR 2026-11-05-agent-panel-data).
        modelBuilder.Entity<TicketRead>(e =>
        {
            e.ToTable($"{prefix}ticket_reads");
            e.HasIndex(r => new { r.UserId, r.TicketId }).IsUnique();
            e.HasIndex(r => r.TicketId);
            e.HasOne<Ticket>().WithMany().HasForeignKey(r => r.TicketId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CustomerPresence>(e =>
        {
            e.ToTable($"{prefix}customer_presence");
            e.HasIndex(p => new { p.SubjectType, p.SubjectId }).IsUnique();
        });

        modelBuilder.Entity<AgentNotification>(e =>
        {
            e.ToTable($"{prefix}notifications");
            e.HasIndex(n => new { n.UserId, n.ReadAt });
        });

        modelBuilder.Entity<Ticket>().HasIndex(t => t.LastCustomerActivityAt);
        // Existing agents are offline until they set a status.
        modelBuilder.Entity<AgentProfile>().Property(p => p.ChatStatus).HasDefaultValue("offline");

        modelBuilder.Entity<TicketFollower>(e =>
        {
            e.ToTable($"{prefix}ticket_followers");
            e.HasIndex(f => new { f.TicketId, f.UserId }).IsUnique();
            e.HasIndex(f => f.UserId);
        });

        modelBuilder.Entity<Attachment>(e =>
        {
            e.ToTable($"{prefix}attachments");
            e.HasIndex(a => new { a.AttachableType, a.AttachableId });
        });

        // Attachments are polymorphic (AttachableType + AttachableId), which EF cannot
        // express as a relationship. Left to convention, these collections became
        // shadow TicketId/ReplyId columns nothing ever wrote, so Include() always
        // came back empty. They are filled by EscalatedDbContext.LoadAttachmentsAsync.
        modelBuilder.Entity<Ticket>().Ignore(t => t.Attachments);
        modelBuilder.Entity<Reply>().Ignore(r => r.Attachments);

        modelBuilder.Entity<TicketActivity>(e =>
        {
            e.ToTable($"{prefix}ticket_activities");
            e.HasIndex(a => a.TicketId);
            e.HasIndex(a => a.CreatedAt);
        });

        modelBuilder.Entity<TicketStatusModel>(e =>
        {
            e.ToTable($"{prefix}ticket_statuses");
            e.HasIndex(s => s.Slug).IsUnique();
        });

        modelBuilder.Entity<TicketLink>(e =>
        {
            e.ToTable($"{prefix}ticket_links");
            e.HasIndex(l => new { l.ParentTicketId, l.ChildTicketId });
        });

        modelBuilder.Entity<TicketSubjectLink>(e =>
        {
            e.ToTable($"{prefix}ticket_subjects");
            e.HasIndex(l => new { l.TicketId, l.SubjectType, l.SubjectId }).IsUnique();
            e.HasIndex(l => new { l.SubjectType, l.SubjectId });
            e.HasOne(l => l.Ticket)
                .WithMany(t => t.Subjects)
                .HasForeignKey(l => l.TicketId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TicketTag>(e =>
        {
            e.ToTable($"{prefix}ticket_tag");
            e.HasKey(tt => new { tt.TicketId, tt.TagId });
            e.HasOne(tt => tt.Ticket).WithMany().HasForeignKey(tt => tt.TicketId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(tt => tt.Tag).WithMany().HasForeignKey(tt => tt.TagId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Tag>(e =>
        {
            e.ToTable($"{prefix}tags");
            e.HasIndex(t => t.Slug).IsUnique();
            e.HasMany(t => t.Tickets).WithMany(t => t.Tags)
                .UsingEntity<TicketTag>(
                    j => j.HasOne(tt => tt.Ticket).WithMany().HasForeignKey(tt => tt.TicketId),
                    j => j.HasOne(tt => tt.Tag).WithMany().HasForeignKey(tt => tt.TagId));
        });

        modelBuilder.Entity<Department>(e =>
        {
            e.ToTable($"{prefix}departments");
            e.HasIndex(d => d.Slug).IsUnique();
            e.HasOne<BusinessSchedule>().WithMany().HasForeignKey(d => d.BusinessScheduleId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<SatisfactionRating>(e =>
        {
            e.ToTable($"{prefix}satisfaction_ratings");
            e.HasIndex(r => r.TicketId).IsUnique();
        });

        modelBuilder.Entity<SlaPolicy>(e =>
        {
            e.ToTable($"{prefix}sla_policies");
            e.HasOne<BusinessSchedule>().WithMany().HasForeignKey(p => p.BusinessScheduleId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<EscalationRule>(e =>
        {
            e.ToTable($"{prefix}escalation_rules");
        });

        modelBuilder.Entity<BusinessSchedule>(e =>
        {
            e.ToTable($"{prefix}business_schedules");
            e.HasMany(b => b.Holidays).WithOne(h => h.Schedule).HasForeignKey(h => h.ScheduleId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Holiday>(e =>
        {
            e.ToTable($"{prefix}holidays");
        });

        modelBuilder.Entity<AgentProfile>(e =>
        {
            e.ToTable($"{prefix}agent_profiles");
            e.HasIndex(a => a.UserId).IsUnique();
        });

        modelBuilder.Entity<AgentCapacity>(e =>
        {
            e.ToTable($"{prefix}agent_capacity");
            e.HasIndex(a => new { a.UserId, a.Channel }).IsUnique();
        });

        modelBuilder.Entity<Skill>(e =>
        {
            e.ToTable($"{prefix}skills");
            e.HasIndex(s => s.Slug).IsUnique();
            e.HasMany(s => s.RoutingTags).WithOne(rt => rt.Skill).HasForeignKey(rt => rt.SkillId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(s => s.RoutingDepartments).WithOne(rd => rd.Skill).HasForeignKey(rd => rd.SkillId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SkillRoutingTag>(e =>
        {
            e.ToTable($"{prefix}skill_routing_tags");
            e.HasOne(rt => rt.Tag).WithMany().HasForeignKey(rt => rt.TagId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(rt => new { rt.SkillId, rt.TagId }).IsUnique();
        });

        modelBuilder.Entity<SkillRoutingDepartment>(e =>
        {
            e.ToTable($"{prefix}skill_routing_departments");
            e.HasOne(rd => rd.Department).WithMany().HasForeignKey(rd => rd.DepartmentId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(rd => new { rd.SkillId, rd.DepartmentId }).IsUnique();
        });

        modelBuilder.Entity<AgentSkill>(e =>
        {
            // The column name is quoted. PostgreSQL folds an unquoted
            // identifier to lower case, so an unquoted Proficiency here asked
            // for a column named "proficiency" -- which does not exist, and
            // CREATE TABLE failed outright. SQLite compares identifiers case
            // insensitively and never noticed.
            var proficiencyRange = $"\"{nameof(AgentSkill.Proficiency)}\" BETWEEN 1 AND 5";

            e.ToTable(
                $"{prefix}agent_skill",
                tb => tb.HasCheckConstraint("CK_escalated_agent_skill_proficiency", proficiencyRange));
            e.HasOne(a => a.Skill).WithMany(s => s.AgentSkills).HasForeignKey(a => a.SkillId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(a => new { a.UserId, a.SkillId }).IsUnique();
        });

        modelBuilder.Entity<CannedResponse>(e =>
        {
            e.ToTable($"{prefix}canned_responses");
        });

        modelBuilder.Entity<Macro>(e =>
        {
            e.ToTable($"{prefix}macros");
        });

        modelBuilder.Entity<SideConversation>(e =>
        {
            e.ToTable($"{prefix}side_conversations");
        });

        modelBuilder.Entity<SideConversationReply>(e =>
        {
            e.ToTable($"{prefix}side_conversation_replies");
        });

        modelBuilder.Entity<InboundEmail>(e =>
        {
            e.ToTable($"{prefix}inbound_emails");
            e.HasIndex(i => i.MessageId);
            e.HasIndex(i => i.DeliveryKey).IsUnique();
        });

        modelBuilder.Entity<Role>(e =>
        {
            e.ToTable($"{prefix}roles");
            e.HasIndex(r => r.Slug).IsUnique();
            e.HasMany(r => r.Permissions).WithMany(p => p.Roles)
                .UsingEntity<RolePermission>(
                    j => j.HasOne(rp => rp.Permission).WithMany().HasForeignKey(rp => rp.PermissionId),
                    j => j.HasOne(rp => rp.Role).WithMany().HasForeignKey(rp => rp.RoleId));
        });

        modelBuilder.Entity<Permission>(e =>
        {
            e.ToTable($"{prefix}permissions");
            e.HasIndex(p => p.Slug).IsUnique();
        });

        modelBuilder.Entity<RolePermission>(e =>
        {
            e.ToTable($"{prefix}role_permission");
            e.HasKey(rp => new { rp.RoleId, rp.PermissionId });
        });

        modelBuilder.Entity<RoleUser>(e =>
        {
            e.ToTable($"{prefix}role_user");
            e.HasKey(ru => new { ru.RoleId, ru.UserId });
            e.HasOne(ru => ru.Role).WithMany(r => r.Users).HasForeignKey(ru => ru.RoleId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ExtensionCode>(e =>
        {
            e.ToTable($"{prefix}extension_codes");
            e.HasIndex(c => c.ExpiresAt);
        });

        modelBuilder.Entity<ApiToken>(e =>
        {
            e.ToTable($"{prefix}api_tokens");
            e.HasIndex(a => a.TokenHash).IsUnique();
        });

        modelBuilder.Entity<AiConnection>(e =>
        {
            e.ToTable($"{prefix}ai_connections");
        });

        // No foreign keys: a request row outlives its ticket and connection.
        modelBuilder.Entity<AiRequest>(e =>
        {
            e.ToTable($"{prefix}ai_requests");
            e.HasIndex(r => r.CreatedAt);
        });

        modelBuilder.Entity<Webhook>(e =>
        {
            e.ToTable($"{prefix}webhooks");
        });

        modelBuilder.Entity<WebhookDelivery>(e =>
        {
            e.ToTable($"{prefix}webhook_deliveries");
            e.HasOne(d => d.Webhook).WithMany(w => w.Deliveries).HasForeignKey(d => d.WebhookId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AuditLog>(e =>
        {
            e.ToTable($"{prefix}audit_logs");
            e.HasIndex(a => new { a.EntityType, a.EntityId });
            e.HasIndex(a => a.UserId);
            e.HasIndex(a => a.CreatedAt);
        });

        modelBuilder.Entity<Plugin>(e =>
        {
            e.ToTable($"{prefix}plugins");
            e.HasIndex(p => p.Slug).IsUnique();
        });

        modelBuilder.Entity<PluginStoreRecord>(e =>
        {
            e.ToTable($"{prefix}plugin_store");
            e.HasIndex(r => new { r.Plugin, r.Collection, r.Key });
        });

        modelBuilder.Entity<TwoFactor>(e =>
        {
            e.ToTable($"{prefix}two_factors");
            e.HasIndex(t => t.UserId).IsUnique();
            e.Ignore(t => t.IsConfirmed);
        });

        modelBuilder.Entity<SsoMessageId>(e =>
        {
            e.ToTable($"{prefix}sso_message_ids");
            e.HasIndex(m => new { m.Kind, m.MessageId }).IsUnique();
            e.HasIndex(m => m.ExpiresAt);
        });

        modelBuilder.Entity<CustomField>(e =>
        {
            e.ToTable($"{prefix}custom_fields");
            e.HasIndex(f => f.Slug).IsUnique();
            e.Property(f => f.Context).HasDefaultValue("ticket");
            e.HasMany(f => f.Values).WithOne(v => v.CustomField).HasForeignKey(v => v.CustomFieldId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CustomFieldValue>(e =>
        {
            e.ToTable($"{prefix}custom_field_values");
            e.HasIndex(v => new { v.EntityType, v.EntityId });
            e.HasIndex(v => new { v.CustomFieldId, v.EntityType, v.EntityId }).IsUnique();
        });

        modelBuilder.Entity<CustomObject>(e =>
        {
            e.ToTable($"{prefix}custom_objects");
            e.HasIndex(o => o.Slug).IsUnique();
            e.HasMany(o => o.Records).WithOne(r => r.Object).HasForeignKey(r => r.ObjectId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CustomObjectRecord>(e =>
        {
            e.ToTable($"{prefix}custom_object_records");
        });

        modelBuilder.Entity<ImportJob>(e =>
        {
            e.ToTable($"{prefix}import_jobs");
        });

        modelBuilder.Entity<ImportSourceMap>(e =>
        {
            e.ToTable($"{prefix}import_source_maps");
            e.HasIndex(m => new { m.ImportJobId, m.EntityType, m.SourceId })
                .IsUnique()
                .HasDatabaseName("IX_import_source_maps_unique_source");
        });

        modelBuilder.Entity<EscalatedSettings>(e =>
        {
            e.ToTable($"{prefix}settings");
            e.HasIndex(s => s.Key).IsUnique();
            e.Property(s => s.Type).HasMaxLength(32).IsRequired();
            e.Property(s => s.Group).HasMaxLength(100);
        });

        modelBuilder.Entity<Automation>(e =>
        {
            e.ToTable($"{prefix}automations");
        });

        modelBuilder.Entity<SavedView>(e =>
        {
            e.ToTable($"{prefix}saved_views");
        });

        modelBuilder.Entity<Article>(e =>
        {
            e.ToTable($"{prefix}articles");
            e.HasIndex(a => a.Slug).IsUnique();
            e.HasOne(a => a.Category).WithMany(c => c.Articles).HasForeignKey(a => a.CategoryId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<ArticleCategory>(e =>
        {
            e.ToTable($"{prefix}article_categories");
            e.HasIndex(c => c.Slug).IsUnique();
            e.HasOne(c => c.Parent).WithMany(c => c.Children).HasForeignKey(c => c.ParentId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ChatSession>(e =>
        {
            e.ToTable($"{prefix}chat_sessions");
            e.HasIndex(s => s.TicketId);
            e.HasIndex(s => s.Status);
            e.HasIndex(s => s.AgentId);
            e.HasIndex(s => s.VisitorTokenHash);
            e.HasOne(s => s.Ticket).WithMany(t => t.ChatSessions).HasForeignKey(s => s.TicketId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(s => s.Department).WithMany().HasForeignKey(s => s.DepartmentId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<ChatRoutingRule>(e =>
        {
            e.ToTable($"{prefix}chat_routing_rules");
            e.HasIndex(r => r.Priority);
            e.HasOne(r => r.Department).WithMany().HasForeignKey(r => r.DepartmentId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<GuestVerification>(e =>
        {
            e.ToTable($"{prefix}guest_verifications");
            e.HasIndex(v => new { v.EmailDigest, v.CreatedAt });
            e.HasIndex(v => v.ExpiresAt);
        });

        modelBuilder.Entity<Workflow>(e =>
        {
            e.ToTable($"{prefix}workflows");
            e.HasMany(w => w.WorkflowLogs).WithOne(l => l.Workflow).HasForeignKey(l => l.WorkflowId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkflowDelayedAction>(e =>
        {
            e.ToTable($"{prefix}delayed_actions");
            e.HasIndex(d => new { d.ExecuteAt, d.Executed, d.Cancelled });
            e.HasOne<Workflow>().WithMany().HasForeignKey(d => d.WorkflowId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Ticket>().WithMany().HasForeignKey(d => d.TicketId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkflowLog>(e =>
        {
            e.ToTable($"{prefix}workflow_logs");
            e.HasOne(l => l.Ticket).WithMany().HasForeignKey(l => l.TicketId).OnDelete(DeleteBehavior.Cascade);
            e.Ignore(l => l.Event);
            e.Ignore(l => l.WorkflowName);
            e.Ignore(l => l.TicketReference);
            e.Ignore(l => l.Matched);
            e.Ignore(l => l.ActionsExecutedCount);
            e.Ignore(l => l.ActionDetails);
            e.Ignore(l => l.DurationMs);
            e.Ignore(l => l.Status);
        });

        modelBuilder.Entity<NewsletterList>(e =>
        {
            e.ToTable($"{prefix}newsletter_lists");
            e.HasIndex(l => l.Kind);
            e.HasIndex(l => l.CreatedBy);
            e.Property(l => l.Name).HasMaxLength(255).IsRequired();
            e.Property(l => l.Kind).HasMaxLength(16).IsRequired();
            e.Property(l => l.CreatedBy).HasMaxLength(255);
            e.HasMany(l => l.Members).WithOne(m => m.List).HasForeignKey(m => m.ListId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<NewsletterListMember>(e =>
        {
            e.ToTable($"{prefix}newsletter_list_members");
            e.HasIndex(m => new { m.ListId, m.ContactId }).IsUnique();
            e.HasIndex(m => m.ContactId);
            e.Property(m => m.AddedBy).HasMaxLength(255);
            e.HasOne(m => m.Contact).WithMany().HasForeignKey(m => m.ContactId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<NewsletterTemplate>(e =>
        {
            e.ToTable($"{prefix}newsletter_templates");
            e.Property(t => t.Name).HasMaxLength(255).IsRequired();
            e.Property(t => t.Theme).HasMaxLength(64).IsRequired();
            e.Property(t => t.SubjectTemplate).HasMaxLength(998);
            e.Property(t => t.BodyMarkdown).IsRequired();
            e.Property(t => t.CreatedBy).HasMaxLength(255);
        });

        modelBuilder.Entity<Newsletter>(e =>
        {
            e.ToTable($"{prefix}newsletters");
            e.HasIndex(n => n.Status);
            e.HasIndex(n => n.ScheduledAt);
            e.HasIndex(n => new { n.Status, n.ScheduledAt });
            e.HasIndex(n => n.CreatedBy);
            e.Property(n => n.Subject).HasMaxLength(998).IsRequired();
            e.Property(n => n.FromEmail).HasMaxLength(320).IsRequired();
            e.Property(n => n.FromName).HasMaxLength(255);
            e.Property(n => n.ReplyTo).HasMaxLength(320);
            e.Property(n => n.Theme).HasMaxLength(64);
            e.Property(n => n.Status).HasMaxLength(16).IsRequired();
            e.Property(n => n.CreatedBy).HasMaxLength(255);
            e.Property(n => n.SentBy).HasMaxLength(255);
            e.HasOne(n => n.TargetList).WithMany().HasForeignKey(n => n.TargetListId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(n => n.Template).WithMany().HasForeignKey(n => n.TemplateId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<NewsletterDelivery>(e =>
        {
            e.ToTable($"{prefix}newsletter_deliveries");
            e.HasIndex(d => new { d.NewsletterId, d.Status });
            e.HasIndex(d => d.ContactId);
            e.HasIndex(d => new { d.Status, d.ClaimedAt });
            e.HasIndex(d => d.TrackingToken).IsUnique();
            e.Property(d => d.EmailAtSend).HasMaxLength(320).IsRequired();
            e.Property(d => d.Status).HasMaxLength(16).IsRequired();
            e.Property(d => d.TrackingToken).HasMaxLength(40).IsRequired();
            e.HasOne(d => d.Newsletter).WithMany().HasForeignKey(d => d.NewsletterId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(d => d.Contact).WithMany().HasForeignKey(d => d.ContactId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
