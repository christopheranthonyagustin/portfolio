using Mindora.Core.Options;

namespace Mindora.Core.Publishing;

public enum TargetClass
{
    /// <summary>Original source documents (PDF/DOCX/XLSX/media...) — never written.</summary>
    OriginalSource,
    /// <summary>Notes generated and owned by Mindora (inside the knowledge folder, carrying mindora_id).</summary>
    GeneratedNote,
    /// <summary>CVs, profiles, case studies, portfolio assets — approval required.</summary>
    PortfolioAsset,
    /// <summary>Project documentation under Projects/ — safe refinements may be automatic, substantial ones need approval.</summary>
    ProjectDoc,
    /// <summary>Any other existing user note — approval required for any change.</summary>
    UserNote,
    /// <summary>Outside the vault or otherwise forbidden.</summary>
    Forbidden
}

public enum ChangeRisk { Safe, Substantial }

public enum PublishMode { AutoWrite, ProposeForApproval, Refuse }

public sealed record PolicyDecision(TargetClass Target, PublishMode Mode, string Reason);

/// <summary>Publishing policy (SRS 10). Pure function of target path, ownership and change risk.</summary>
public sealed class PublishingPolicy(PublishingOptions options)
{
    public TargetClass Classify(string vaultRelativePath, bool isMindoraGenerated)
    {
        var rel = vaultRelativePath.Replace('\\', '/');
        if (rel.StartsWith("../") || rel.Contains("/../") || Path.IsPathRooted(rel)) return TargetClass.Forbidden;
        var ext = Path.GetExtension(rel).ToLowerInvariant();
        if (ext != ".md") return TargetClass.OriginalSource;
        var lower = rel.ToLowerInvariant();
        var fileName = Path.GetFileNameWithoutExtension(lower);
        var knowledge = options.KnowledgeFolder.Replace('\\', '/').Trim('/').ToLowerInvariant() + "/";
        if (isMindoraGenerated && lower.StartsWith(knowledge)) return TargetClass.GeneratedNote;
        if (options.ApprovalRequiredPatterns.Any(p => fileName.Contains(p.ToLowerInvariant()) || lower.Split('/').SkipLast(1).Any(seg => seg.Contains(p.ToLowerInvariant()))))
            return TargetClass.PortfolioAsset;
        if (lower.StartsWith("projects/")) return TargetClass.ProjectDoc;
        return TargetClass.UserNote;
    }

    public PolicyDecision Decide(string vaultRelativePath, bool isMindoraGenerated, ChangeRisk risk, bool userEditedSinceLastPublish = false)
    {
        var t = Classify(vaultRelativePath, isMindoraGenerated);
        return t switch
        {
            TargetClass.Forbidden => new(t, PublishMode.Refuse, "Target is outside the vault."),
            TargetClass.OriginalSource => new(t, PublishMode.Refuse, "Original source documents are read-only."),
            TargetClass.GeneratedNote when userEditedSinceLastPublish => new(t, PublishMode.ProposeForApproval, "Generated note was edited by the user since Mindora last wrote it; changes are proposed, not applied."),
            TargetClass.GeneratedNote => new(t, PublishMode.AutoWrite, "Mindora-generated curated note: automatic update allowed."),
            TargetClass.PortfolioAsset => new(t, PublishMode.ProposeForApproval, "CV/profile/case study/portfolio asset: approval required by default."),
            TargetClass.ProjectDoc when risk == ChangeRisk.Safe && options.AutoApplySafeRefinements => new(t, PublishMode.AutoWrite, "Safe, evidence-backed refinement of project documentation (versioned, audited)."),
            TargetClass.ProjectDoc => new(t, PublishMode.ProposeForApproval, risk == ChangeRisk.Safe ? "Project documentation: auto-apply of safe refinements is disabled; proposed for approval." : "Substantial change to project documentation: approval required."),
            _ => new(t, PublishMode.ProposeForApproval, "Existing user note: changes require approval.")
        };
    }
}
