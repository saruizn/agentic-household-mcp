using BuildingBlocks.Domain;

namespace Core.Domain;

public sealed record MemberUpsertOutcome(WorkspaceMember Member, bool WasCreated);

public sealed record MemberArchiveOutcome(WorkspaceMember Member, bool HardDeleted);

public sealed class Workspace : AggregateRoot<Guid>
{
    private readonly List<WorkspaceModule> _modules = [];
    private readonly List<WorkspaceMember> _members = [];
    private readonly List<WorkspaceNote> _notes = [];
    private readonly List<MemberInvite> _invites = [];

    private Workspace()
    {
    }

    private Workspace(Guid id, string name, string timeZone, DateTimeOffset createdAtUtc)
        : base(id)
    {
        Name = name.Trim();
        TimeZone = timeZone.Trim();
        CreatedAtUtc = createdAtUtc;
    }

    public string Name { get; private set; } = string.Empty;
    public string TimeZone { get; private set; } = "UTC";
    public DateTimeOffset CreatedAtUtc { get; private set; }

    public IReadOnlyCollection<WorkspaceModule> Modules => _modules.AsReadOnly();
    public IReadOnlyCollection<WorkspaceMember> Members => _members.AsReadOnly();
    public IReadOnlyCollection<WorkspaceNote> Notes => _notes.AsReadOnly();
    public IReadOnlyCollection<MemberInvite> Invites => _invites.AsReadOnly();

    public static Result<Workspace> Create(
        string name,
        string timeZone,
        string creatorUserId,
        string creatorAlias,
        IEnumerable<string>? initialModules,
        IEnumerable<string>? initialManagedAliases,
        DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return DomainError.Validation(
                "El nombre del espacio no puede estar vacío.",
                suggestedNextStep: "Proporciona un nombre descriptivo como 'Piso Centro' o 'Viaje Japón'.");
        }

        if (string.IsNullOrWhiteSpace(creatorUserId))
        {
            return DomainError.Unauthorized();
        }

        var effectiveTimeZone = string.IsNullOrWhiteSpace(timeZone) ? "UTC" : timeZone.Trim();
        var effectiveCreatorAlias = string.IsNullOrWhiteSpace(creatorAlias) ? "Admin" : creatorAlias.Trim();

        var workspace = new Workspace(Guid.NewGuid(), name, effectiveTimeZone, now);

        var moduleSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CORE" };
        if (initialModules is not null)
        {
            foreach (var mod in initialModules.Where(m => !string.IsNullOrWhiteSpace(m)))
            {
                moduleSet.Add(mod.Trim().ToUpperInvariant());
            }
        }

        foreach (var mod in moduleSet)
        {
            workspace._modules.Add(new WorkspaceModule(workspace.Id, mod, true, now));
        }

        var creator = new WorkspaceMember(
            Guid.NewGuid(),
            workspace.Id,
            effectiveCreatorAlias,
            MemberRole.Admin,
            MemberStatus.Linked,
            creatorUserId,
            now);

        workspace._members.Add(creator);

        if (initialManagedAliases is not null)
        {
            foreach (var alias in initialManagedAliases.Where(a => !string.IsNullOrWhiteSpace(a)))
            {
                workspace.UpsertManagedMember(alias, MemberRole.Member, now);
            }
        }

        return workspace;
    }

    public WorkspaceMember? FindMemberByUserId(string userId) =>
        _members.FirstOrDefault(m =>
            m.Status == MemberStatus.Linked &&
            string.Equals(m.UserId, userId, StringComparison.Ordinal));

    public WorkspaceMember? FindMemberById(Guid memberId) =>
        _members.FirstOrDefault(m => m.Id == memberId);

    public WorkspaceMember? FindMemberByAlias(string alias)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            return null;
        }

        var normalized = AliasNormalizer.Normalize(alias);
        return _members.FirstOrDefault(m => m.NormalizedAlias == normalized);
    }

    public Result<MemberUpsertOutcome> UpsertManagedMember(
        string alias,
        MemberRole? role,
        DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            return DomainError.Validation(
                "El alias del miembro no puede estar vacío.",
                suggestedNextStep: "Proporciona un alias único dentro del espacio (ej. 'Ana', 'Luis').");
        }

        var normalized = AliasNormalizer.Normalize(alias);
        var existing = _members.FirstOrDefault(m => m.NormalizedAlias == normalized);

        if (existing is not null)
        {
            if (existing.Status == MemberStatus.Archived)
            {
                return DomainError.Conflict(
                    "MEMBER_ARCHIVED",
                    $"El alias '{existing.Alias}' pertenece a un miembro archivado.",
                    currentContext: $"MemberId={existing.Id}, Status=ARCHIVED",
                    suggestedNextStep: "Usa un alias distinto para un nuevo participante o conserva el miembro archivado solo para historial/liquidación.");
            }

            if (role.HasValue && role.Value != MemberRole.Admin && existing.Role == MemberRole.Admin)
            {
                if (CountActiveAdmins() <= 1)
                {
                    return DomainError.Conflict(
                        "LAST_ADMIN_PROTECTED",
                        $"No se puede degradar a '{existing.Alias}' porque es el único ADMIN activo del espacio.",
                        currentContext: $"ActiveAdmins=1, TargetMemberId={existing.Id}",
                        suggestedNextStep: "Promueve primero a otro miembro activo a ADMIN antes de cambiar el rol.");
                }

                if (existing.Status == MemberStatus.Linked && CountLinkedAdmins() <= 1)
                {
                    return DomainError.Conflict(
                        "LAST_LINKED_ADMIN_PROTECTED",
                        $"No se puede degradar a '{existing.Alias}' porque es el único ADMIN vinculado a una cuenta real.",
                        currentContext: $"LinkedAdmins=1, TargetMemberId={existing.Id}",
                        suggestedNextStep: "Promueve primero a otro miembro LINKED a ADMIN antes de cambiar el rol.");
                }
            }

            existing.UpdateDetails(alias, role);
            return new MemberUpsertOutcome(existing, WasCreated: false);
        }

        var created = new WorkspaceMember(
            Guid.NewGuid(),
            Id,
            alias,
            role ?? MemberRole.Member,
            MemberStatus.Managed,
            userId: null,
            createdAtUtc: now);

        _members.Add(created);
        return new MemberUpsertOutcome(created, WasCreated: true);
    }

    public Result<WorkspaceMember> ChangeMemberRole(Guid memberId, MemberRole newRole)
    {
        var member = FindMemberById(memberId);
        if (member is null)
        {
            return DomainError.NotFound(
                "MEMBER_NOT_FOUND",
                $"No se encontró el miembro '{memberId}' en el espacio '{Name}'.",
                suggestedNextStep: $"Consulta core://workspaces/{Id} para ver los memberId válidos.");
        }

        if (member.Status == MemberStatus.Archived)
        {
            return DomainError.Conflict(
                "MEMBER_ARCHIVED",
                $"No se puede cambiar el rol del miembro archivado '{member.Alias}'.",
                suggestedNextStep: "Solo se pueden modificar roles de miembros activos (LINKED o MANAGED).");
        }

        if (member.Role == MemberRole.Admin && newRole != MemberRole.Admin)
        {
            if (CountActiveAdmins() <= 1)
            {
                return DomainError.Conflict(
                    "LAST_ADMIN_PROTECTED",
                    $"No se puede degradar a '{member.Alias}' porque es el único ADMIN activo del espacio.",
                    currentContext: $"ActiveAdmins=1, WorkspaceId={Id}",
                    suggestedNextStep: "Promueve primero a otro miembro activo a ADMIN.");
            }

            if (member.Status == MemberStatus.Linked && CountLinkedAdmins() <= 1)
            {
                return DomainError.Conflict(
                    "LAST_LINKED_ADMIN_PROTECTED",
                    $"No se puede degradar a '{member.Alias}' porque es el único ADMIN vinculado a una cuenta real.",
                    currentContext: $"LinkedAdmins=1, WorkspaceId={Id}",
                    suggestedNextStep: "Promueve primero a otro miembro LINKED a ADMIN.");
            }
        }

        member.SetRole(newRole);
        return member;
    }

    public Result<WorkspaceMember> UnlinkUser(Guid memberId)
    {
        var member = FindMemberById(memberId);
        if (member is null)
        {
            return DomainError.NotFound(
                "MEMBER_NOT_FOUND",
                $"No se encontró el miembro '{memberId}' en el espacio '{Name}'.",
                suggestedNextStep: $"Consulta core://workspaces/{Id} para obtener los memberId válidos.");
        }

        if (member.Status == MemberStatus.Archived)
        {
            return DomainError.Conflict(
                "MEMBER_ARCHIVED",
                $"El miembro '{member.Alias}' está archivado y ya no tiene cuenta vinculada.",
                suggestedNextStep: "No se requiere desvinculación.");
        }

        if (member.Status == MemberStatus.Managed)
        {
            return member;
        }

        if (member.Role == MemberRole.Admin && CountLinkedAdmins() <= 1)
        {
            return DomainError.Conflict(
                "LAST_LINKED_ADMIN_PROTECTED",
                $"No se puede desvincular a '{member.Alias}' porque es el único ADMIN vinculado a una cuenta real.",
                currentContext: $"LinkedAdmins=1, WorkspaceId={Id}",
                suggestedNextStep: "Vincula o promueve a otro miembro LINKED como ADMIN antes de desvincular esta cuenta.");
        }

        member.UnlinkUser();
        foreach (var invite in _invites.Where(i => i.MemberId == member.Id && !i.IsClaimed))
        {
            invite.Revoke();
        }

        return member;
    }

    public Result<MemberArchiveOutcome> ArchiveOrRemoveMember(
        Guid memberId,
        bool hasHistoricalActivity,
        DateTimeOffset now)
    {
        var member = FindMemberById(memberId);
        if (member is null)
        {
            return DomainError.NotFound(
                "MEMBER_NOT_FOUND",
                $"No se encontró el miembro '{memberId}' en el espacio '{Name}'.",
                suggestedNextStep: $"Consulta core://workspaces/{Id} para revisar la lista de miembros.");
        }

        if (member.Status == MemberStatus.Archived)
        {
            return new MemberArchiveOutcome(member, HardDeleted: false);
        }

        if (member.Role == MemberRole.Admin && CountActiveAdmins() <= 1)
        {
            return DomainError.Conflict(
                "LAST_ADMIN_PROTECTED",
                $"No se puede archivar ni eliminar a '{member.Alias}' porque es el único ADMIN activo del espacio.",
                currentContext: $"ActiveAdmins=1, WorkspaceId={Id}",
                suggestedNextStep: "Promueve a otro miembro activo a ADMIN antes de dar de baja a este participante.");
        }

        if (member.Role == MemberRole.Admin && member.Status == MemberStatus.Linked && CountLinkedAdmins() <= 1)
        {
            return DomainError.Conflict(
                "LAST_LINKED_ADMIN_PROTECTED",
                $"No se puede dar de baja a '{member.Alias}' porque dejaría el espacio sin ningún ADMIN conectado (LINKED).",
                currentContext: $"LinkedAdmins=1, WorkspaceId={Id}",
                suggestedNextStep: "Promueve a otro miembro LINKED a ADMIN antes de archivarlo.");
        }

        if (!hasHistoricalActivity)
        {
            _members.Remove(member);
            return new MemberArchiveOutcome(member, HardDeleted: true);
        }

        member.Archive(now);
        return new MemberArchiveOutcome(member, HardDeleted: false);
    }

    public Result<MemberInvite> GenerateInvite(
        Guid targetMemberId,
        Guid actorMemberId,
        string code,
        DateTimeOffset now,
        TimeSpan lifetime)
    {
        var member = FindMemberById(targetMemberId);
        if (member is null)
        {
            return DomainError.NotFound(
                "MEMBER_NOT_FOUND",
                $"No se encontró el miembro '{targetMemberId}' en el espacio '{Name}'.",
                suggestedNextStep: $"Consulta core://workspaces/{Id} para comprobar el memberId.");
        }

        if (member.Status == MemberStatus.Linked)
        {
            return DomainError.Conflict(
                "MEMBER_ALREADY_LINKED",
                $"El miembro '{member.Alias}' ya está vinculado a un usuario.",
                currentContext: $"MemberId={member.Id}, Status=LINKED",
                suggestedNextStep: "Si necesitas reasignarlo, primero desvincula el usuario actual con UNLINK_USER.");
        }

        if (member.Status == MemberStatus.Archived)
        {
            return DomainError.Conflict(
                "MEMBER_ARCHIVED",
                $"No se puede generar invitación para el miembro archivado '{member.Alias}'.",
                suggestedNextStep: "Crea un miembro activo nuevo si esta persona vuelve a entrar.");
        }

        var invite = new MemberInvite(Id, member.Id, code, actorMemberId, now, now.Add(lifetime));
        _invites.Add(invite);
        return invite;
    }

    public Result<WorkspaceMember> ClaimInvite(string code, string claimingUserId, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return DomainError.Validation(
                "El código de invitación no puede estar vacío.",
                suggestedNextStep: "Solicita al ADMIN del espacio que genere un código con manage_member_link (GENERATE_INVITE).");
        }

        var normalizedCode = code.Trim().ToUpperInvariant();
        var invite = _invites.FirstOrDefault(i => string.Equals(i.Code, normalizedCode, StringComparison.Ordinal));
        if (invite is null)
        {
            return DomainError.NotFound(
                "INVITE_NOT_FOUND",
                $"No existe ninguna invitación con el código '{normalizedCode}'.",
                suggestedNextStep: "Verifica el código o pide al ADMIN generar una nueva invitación.");
        }

        if (invite.IsClaimed)
        {
            return DomainError.Conflict(
                "INVITE_ALREADY_CLAIMED",
                $"La invitación '{normalizedCode}' ya fue canjeada.",
                suggestedNextStep: "Consulta core://context/me para confirmar si ya perteneces al espacio.");
        }

        if (invite.ExpiresAtUtc <= now)
        {
            return DomainError.Conflict(
                "INVITE_EXPIRED",
                $"La invitación '{normalizedCode}' ha expirado.",
                currentContext: $"ExpiredAtUtc={invite.ExpiresAtUtc:O}",
                suggestedNextStep: "Pide al ADMIN que genere un nuevo código con manage_member_link (GENERATE_INVITE).");
        }

        var alreadyInWorkspace = FindMemberByUserId(claimingUserId);
        if (alreadyInWorkspace is not null)
        {
            return DomainError.Conflict(
                "USER_ALREADY_LINKED_IN_WORKSPACE",
                $"Tu usuario ya está vinculado al miembro '{alreadyInWorkspace.Alias}' en este espacio.",
                currentContext: $"WorkspaceId={Id}, ExistingMemberId={alreadyInWorkspace.Id}",
                suggestedNextStep: "Un usuario solo puede estar vinculado a un miembro por espacio.");
        }

        var member = FindMemberById(invite.MemberId);
        if (member is null || member.Status != MemberStatus.Managed)
        {
            return DomainError.Conflict(
                "MEMBER_NOT_CLAIMABLE",
                "El miembro asociado a la invitación ya no está en estado MANAGED.",
                suggestedNextStep: "Consulta core://workspaces/{workspaceId} o pide ayuda a un ADMIN.");
        }

        member.LinkToUser(claimingUserId);
        invite.MarkClaimed(claimingUserId, now);
        return member;
    }

    public Result<WorkspaceModule> SetModuleEnabled(string moduleName, bool isEnabled, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(moduleName))
        {
            return DomainError.Validation(
                "El nombre del módulo es obligatorio.",
                suggestedNextStep: "Especifica un módulo válido (ej. 'FINANCE' o 'PANTRY').");
        }

        var normalized = moduleName.Trim().ToUpperInvariant();
        if (normalized == "CORE" && !isEnabled)
        {
            return DomainError.Conflict(
                "CORE_MODULE_CANNOT_BE_DISABLED",
                "El módulo CORE no se puede desactivar porque gestiona los espacios y miembros.",
                suggestedNextStep: "Solo puedes desactivar módulos funcionales como FINANCE o PANTRY.");
        }

        var existing = _modules.FirstOrDefault(m => string.Equals(m.ModuleName, normalized, StringComparison.Ordinal));
        if (existing is null)
        {
            existing = new WorkspaceModule(Id, normalized, isEnabled, now);
            _modules.Add(existing);
            return existing;
        }

        existing.SetEnabled(isEnabled, now);
        return existing;
    }

    public Result<WorkspaceNote> AddNote(string content, Guid? memberId, string createdByUserId, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return DomainError.Validation(
                "El contenido de la nota no puede estar vacío.",
                suggestedNextStep: "Escribe una nota breve de contexto compartido (ej. 'Ana es vegetariana').");
        }

        if (memberId.HasValue && FindMemberById(memberId.Value) is null)
        {
            return DomainError.NotFound(
                "MEMBER_NOT_FOUND",
                $"No se encontró el miembro '{memberId}' en el espacio '{Name}'.",
                suggestedNextStep: $"Consulta core://workspaces/{Id} para ver los memberId válidos.");
        }

        var note = new WorkspaceNote(Id, memberId, content, createdByUserId, now);
        _notes.Add(note);
        return note;
    }

    public Result<WorkspaceNote> RemoveNote(Guid noteId)
    {
        var note = _notes.FirstOrDefault(n => n.Id == noteId);
        if (note is null)
        {
            return DomainError.NotFound(
                "NOTE_NOT_FOUND",
                $"No se encontró la nota '{noteId}' en el espacio '{Name}'.",
                suggestedNextStep: $"Consulta core://workspaces/{Id} para ver los noteId existentes.");
        }

        _notes.Remove(note);
        return note;
    }

    public int CountActiveAdmins() =>
        _members.Count(m => m.IsActive && m.Role == MemberRole.Admin);

    public int CountLinkedAdmins() =>
        _members.Count(m => m.Status == MemberStatus.Linked && m.Role == MemberRole.Admin);
}
