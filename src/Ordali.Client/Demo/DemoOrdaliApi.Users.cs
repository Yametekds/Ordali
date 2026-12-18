using System.Net;
using Ordali.Client.Models;

namespace Ordali.Client.Demo;

// Profiles and templates of the demo mode.
public sealed partial class DemoOrdaliApi
{
    public Task<IReadOnlyList<ProfileTemplate>> GetTemplatesAsync(CancellationToken cancellationToken = default)
    {
        EnsureCanSeeTemplates();
        lock (_lock)
        {
            return Result<IReadOnlyList<ProfileTemplate>>([.. _templates.OrderBy(t => t.Category).ThenBy(t => t.Name, StringComparer.CurrentCulture)]);
        }
    }

    public Task<ProfileTemplate> GetTemplateAsync(Guid id, CancellationToken cancellationToken = default)
    {
        EnsureCanSeeTemplates();
        lock (_lock)
        {
            return Result(FindTemplate(id));
        }
    }

    public Task<ProfileTemplate> CreateTemplateAsync(ProfileTemplateInput input, CancellationToken cancellationToken = default)
    {
        EnsureAdmin();
        lock (_lock)
        {
            var template = ToTemplate(Guid.NewGuid(), input);
            _templates.Add(template);
            return Result(template);
        }
    }

    public Task<ProfileTemplate> UpdateTemplateAsync(Guid id, ProfileTemplateInput input, CancellationToken cancellationToken = default)
    {
        EnsureAdmin();
        lock (_lock)
        {
            var index = _templates.IndexOf(FindTemplate(id));
            var template = ToTemplate(id, input);
            _templates[index] = template;
            return Result(template);
        }
    }

    public Task DeleteTemplateAsync(Guid id, CancellationToken cancellationToken = default)
    {
        EnsureAdmin();
        lock (_lock)
        {
            _templates.Remove(FindTemplate(id));

            // Profiles made from it keep their permissions; they just lose the link to the template.
            for (var i = 0; i < _users.Count; i++)
            {
                if (_users[i].TemplateId == id)
                {
                    _users[i] = _users[i] with { TemplateId = null, TemplateName = null };
                }
            }

            for (var i = 0; i < _deletedUsers.Count; i++)
            {
                if (_deletedUsers[i].Profile.TemplateId == id)
                {
                    _deletedUsers[i] = _deletedUsers[i] with { Profile = _deletedUsers[i].Profile with { TemplateId = null, TemplateName = null } };
                }
            }

            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<UserProfile>> GetUsersAsync(CancellationToken cancellationToken = default)
    {
        Ensure(Permissions.UsersView);
        lock (_lock)
        {
            return Result<IReadOnlyList<UserProfile>>([.. _users.OrderByDescending(u => u.Category).ThenBy(u => u.Name, StringComparer.CurrentCulture)]);
        }
    }

    public Task<UserProfile> GetUserAsync(Guid id, CancellationToken cancellationToken = default)
    {
        Ensure(Permissions.UsersView);
        lock (_lock)
        {
            return Result(FindUser(id));
        }
    }

    public Task<UserProfile> CreateUserAsync(NewUserInput input, CancellationToken cancellationToken = default)
    {
        var creator = Ensure(Permissions.UsersCreate);
        lock (_lock)
        {
            var email = input.Email.Trim().ToLowerInvariant();
            if (_users.Any(u => string.Equals(u.Email, email, StringComparison.OrdinalIgnoreCase)))
            {
                throw Invalid(nameof(NewUserInput.Email), Text.Get("Ya hay un perfil con ese email."));
            }

            if (_deletedUsers.Any(d => string.Equals(d.Profile.Email, email, StringComparison.OrdinalIgnoreCase)))
            {
                throw Invalid(nameof(NewUserInput.Email), Text.Get("Hay un perfil eliminado con ese email. Un administrador puede recuperarlo desde Usuarios eliminados."));
            }

            var template = input.TemplateId is { } templateId
                ? _templates.FirstOrDefault(t => t.Id == templateId)
                : null;
            if (template is null)
            {
                throw Invalid(nameof(NewUserInput.TemplateId), Text.Get("Elige una plantilla."));
            }

            // Nobody can hand out permissions they do not hold themselves.
            if (!template.Permissions.All(creator.Can))
            {
                throw new ApiException(HttpStatusCode.Forbidden, Text.Get("Esa plantilla da permisos que tú no tienes."));
            }

            var user = new UserProfile(
                Guid.NewGuid(), input.Name.Trim(), email, template.Category, template.Id, template.Name,
                template.Permissions, true, _time.GetUtcNow());
            _users.Add(user);
            _passwords[user.Id] = input.Password;
            return Result(user);
        }
    }

    public Task<UserProfile> UpdateUserAccessAsync(Guid id, UserAccessInput input, CancellationToken cancellationToken = default)
    {
        var admin = EnsureAdmin();
        lock (_lock)
        {
            var user = FindUser(id);
            if (user.Id == admin.Id && (input.Category != UserCategory.Admin || !input.Active))
            {
                throw new ApiException(HttpStatusCode.Conflict, Text.Get("No puedes quitarte a ti mismo el rol de administrador ni desactivarte."));
            }

            var updated = user with
            {
                Category = input.Category,
                Permissions = input.Category == UserCategory.Admin ? Permissions.All : ValidPermissions(input.Permissions),
                Active = input.Active,
            };
            _users[_users.IndexOf(user)] = updated;
            return Result(updated);
        }
    }

    public Task DeleteUserAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var admin = EnsureAdmin();
        lock (_lock)
        {
            var user = FindUser(id);
            if (user.Id == admin.Id)
            {
                throw new ApiException(HttpStatusCode.Conflict, Text.Get("No puedes eliminar tu propio perfil."));
            }

            _users.Remove(user);
            _deletedUsers.Add((user, _time.GetUtcNow(), admin.Name));
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<DeletedUser>> GetDeletedUsersAsync(CancellationToken cancellationToken = default)
    {
        EnsureAdmin();
        lock (_lock)
        {
            return Result<IReadOnlyList<DeletedUser>>([.. _deletedUsers
                .OrderByDescending(d => d.DeletedAt)
                .Select(d => new DeletedUser(
                    d.Profile.Id, d.Profile.Name, d.Profile.Email, d.Profile.Category, d.Profile.TemplateName, d.DeletedAt, d.DeletedBy))]);
        }
    }

    public Task<UserProfile> RestoreUserAsync(Guid id, CancellationToken cancellationToken = default)
    {
        EnsureAdmin();
        lock (_lock)
        {
            var index = _deletedUsers.FindIndex(d => d.Profile.Id == id);
            if (index < 0)
            {
                throw new ApiException(HttpStatusCode.NotFound, Text.Get("El perfil no existe."));
            }

            var user = _deletedUsers[index].Profile;
            _deletedUsers.RemoveAt(index);
            _users.Add(user);
            return Result(user);
        }
    }

    private void EnsureCanSeeTemplates()
    {
        var user = EnsureSignedIn();
        if (!user.Can(Permissions.UsersCreate) && !user.Can(Permissions.UsersView))
        {
            throw Forbidden();
        }
    }

    private ProfileTemplate ToTemplate(Guid id, ProfileTemplateInput input)
    {
        var name = input.Name.Trim();
        if (_templates.Any(t => t.Id != id && string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw Invalid(nameof(ProfileTemplateInput.Name), Text.Get("Ya hay una plantilla con ese nombre."));
        }

        if (input.Category == UserCategory.Admin)
        {
            throw Invalid(nameof(ProfileTemplateInput.Category), Text.Get("Las plantillas no pueden crear administradores; asciende el perfil después."));
        }

        return new ProfileTemplate(
            id, name, string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim(), input.Category,
            ValidPermissions(input.Permissions));
    }

    private static string[] ValidPermissions(IEnumerable<string> permissions)
    {
        var list = permissions.Distinct().ToArray();
        var unknown = list.Where(p => !Permissions.IsKnown(p)).ToList();
        if (unknown.Count > 0)
        {
            throw Invalid("Permissions", Text.Format("Permisos desconocidos: {0}.", string.Join(", ", unknown)));
        }

        // Keep the catalogue order so lists read the same everywhere.
        return [.. Permissions.All.Where(list.Contains)];
    }

    private string PasswordOf(UserProfile user) => _passwords.GetValueOrDefault(user.Id, DemoData.Password);

    private ProfileTemplate FindTemplate(Guid id) =>
        _templates.FirstOrDefault(t => t.Id == id) ?? throw new ApiException(HttpStatusCode.NotFound, Text.Get("La plantilla no existe."));

    private UserProfile FindUser(Guid id) =>
        _users.FirstOrDefault(u => u.Id == id) ?? throw new ApiException(HttpStatusCode.NotFound, Text.Get("El perfil no existe."));
}
