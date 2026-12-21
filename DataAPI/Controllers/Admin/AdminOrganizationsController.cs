using DataAPI.Infrastructure;
using DataAPI.Infrastructure.Audit;
using DataAPI.Infrastructure.Auth;
using DataAPI.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace DataAPI.Controllers.Admin;

[ApiController]
[Route("api/admin/organizations")]
[Authorize(Policy = AuthPolicies.Admin)]
public class AdminOrganizationsController : ControllerBase
{
    private readonly PharmacyDbContext _db;
    private readonly ITenantContext _tenant;
    private readonly SessionService _sessions;

    public AdminOrganizationsController(PharmacyDbContext db, ITenantContext tenant, SessionService sessions)
    {
        _db = db;
        _tenant = tenant;
        _sessions = sessions;
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<OrganizationDto>>> GetAll(
        [FromQuery] string? search,
        CancellationToken cancellationToken)
    {
        var query = _db.Organizations.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = Common.QueryHelpers.ContainsPattern(search.Trim());
            query = query.Where(o => EF.Functions.ILike(o.Name, pattern) || EF.Functions.ILike(o.Inn, pattern));
        }

        var items = await query
            .OrderBy(o => o.Name)
            .Select(Projection)
            .ToListAsync(cancellationToken);

        return Ok(items);
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<OrganizationDto>> GetById(Guid id, CancellationToken cancellationToken)
    {
        var item = await _db.Organizations.AsNoTracking()
            .Where(o => o.Id == id)
            .Select(Projection)
            .FirstOrDefaultAsync(cancellationToken);

        return item is null ? NotFound("Организация не найдена.") : Ok(item);
    }

    [HttpPost]
    public async Task<ActionResult<OrganizationDto>> Create(OrganizationRequest request, CancellationToken cancellationToken)
    {
        var error = Validate(request);

        if (error is not null)
        {
            return BadRequest(error);
        }

        if (await DuplicateExistsAsync(request, null, cancellationToken))
        {
            return Conflict("Организация с таким ИНН и КПП уже существует.");
        }

        var organization = new Organization
        {
            Id = Guid.NewGuid(),
            CreatedAt = DateTime.UtcNow
        };

        Apply(organization, request);
        _db.Organizations.Add(organization);

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);

        // Филиал и единицы измерения по умолчанию для новой организации.
        await DatabaseInitializer.SeedDefaultsAsync(
            (NpgsqlConnection)_db.Database.GetDbConnection(),
            (NpgsqlTransaction)transaction.GetDbTransaction(),
            organization.Id,
            cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        HttpContext.Audit().EntityId = organization.Id.ToString();
        HttpContext.Audit().Message = $"Создана организация «{organization.Name}» (ИНН {organization.Inn})";

        var created = await _db.Organizations.AsNoTracking()
            .Where(o => o.Id == organization.Id)
            .Select(Projection)
            .FirstAsync(cancellationToken);

        return CreatedAtAction(nameof(GetById), new { id = organization.Id }, created);
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, OrganizationRequest request, CancellationToken cancellationToken)
    {
        var error = Validate(request);

        if (error is not null)
        {
            return BadRequest(error);
        }

        var organization = await _db.Organizations
            .Include(o => o.Contacts)
            .FirstOrDefaultAsync(o => o.Id == id, cancellationToken);

        if (organization is null)
        {
            return NotFound("Организация не найдена.");
        }

        if (!request.IsActive && id == _tenant.OrganizationId)
        {
            return BadRequest("Нельзя отключить организацию, в которую входит текущий администратор.");
        }

        if (await DuplicateExistsAsync(request, id, cancellationToken))
        {
            return Conflict("Организация с таким ИНН и КПП уже существует.");
        }

        if (organization.IsActive && !request.IsActive)
        {
            var otherAdmins = await _db.Users.CountAsync(u =>
                u.Role == UserRoles.Administrator && u.IsActive && u.Organization!.IsActive && u.OrganizationId != id,
                cancellationToken);

            if (otherAdmins == 0)
            {
                return BadRequest("Нельзя отключить организацию: в системе не останется активных администраторов.");
            }
        }

        var wasActive = organization.IsActive;

        _db.OrganizationContacts.RemoveRange(organization.Contacts);
        organization.Contacts.Clear();
        Apply(organization, request);

        await _db.SaveChangesAsync(cancellationToken);

        if (wasActive && !organization.IsActive)
        {
            _sessions.ResetCache();
        }

        HttpContext.Audit().Message = $"Изменена организация «{organization.Name}» (ИНН {organization.Inn})"
            + (wasActive != organization.IsActive ? organization.IsActive ? ", включена" : ", отключена" : string.Empty);

        return NoContent();
    }

    /// <summary>Удаляет организацию вместе с её пользователями, данными и настройками.</summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        if (id == _tenant.OrganizationId)
        {
            return BadRequest("Нельзя удалить организацию, в которую входит текущий администратор.");
        }

        var organization = await _db.Organizations.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id, cancellationToken);

        if (organization is null)
        {
            return NotFound("Организация не найдена.");
        }

        var otherAdmins = await _db.Users.CountAsync(u =>
            u.Role == UserRoles.Administrator && u.IsActive && u.Organization!.IsActive && u.OrganizationId != id,
            cancellationToken);

        if (otherAdmins == 0)
        {
            return BadRequest("Нельзя удалить организацию: в системе не останется активных администраторов.");
        }

        // Пользователи, сеансы, контакты, настройки и все данные удаляются каскадно (ON DELETE CASCADE).
        await _db.Organizations.Where(o => o.Id == id).ExecuteDeleteAsync(cancellationToken);
        _sessions.ResetCache();

        HttpContext.Audit().Message = $"Удалена организация «{organization.Name}» (ИНН {organization.Inn}) со всеми данными";

        return NoContent();
    }

    private static readonly System.Linq.Expressions.Expression<Func<Organization, OrganizationDto>> Projection = o =>
        new OrganizationDto
        {
            Id = o.Id,
            Inn = o.Inn,
            Kpp = o.Kpp,
            Name = o.Name,
            LegalForm = o.LegalForm,
            IsActive = o.IsActive,
            Tariff = o.Tariff,
            CreatedAt = o.CreatedAt,
            UserCount = o.Users.Count,
            Contacts = o.Contacts
                .OrderBy(c => c.SortOrder)
                .Select(c => new ContactDto { Kind = c.Kind, Value = c.Value })
                .ToList()
        };

    private Task<bool> DuplicateExistsAsync(OrganizationRequest request, Guid? exceptId, CancellationToken cancellationToken)
    {
        var inn = request.Inn.Trim();
        var kpp = (request.Kpp ?? string.Empty).Trim();

        return _db.Organizations.AnyAsync(o => o.Inn == inn && o.Kpp == kpp && o.Id != exceptId, cancellationToken);
    }

    private static void Apply(Organization organization, OrganizationRequest request)
    {
        organization.Inn = request.Inn.Trim();
        organization.Kpp = request.LegalForm == LegalForm.Individual ? string.Empty : (request.Kpp ?? string.Empty).Trim();
        organization.Name = request.Name.Trim();
        organization.LegalForm = request.LegalForm;
        organization.IsActive = request.IsActive;
        organization.Tariff = (request.Tariff ?? string.Empty).Trim();

        var order = 0;

        foreach (var contact in request.Contacts.Where(c => !string.IsNullOrWhiteSpace(c.Value)))
        {
            organization.Contacts.Add(new OrganizationContact
            {
                Id = Guid.NewGuid(),
                OrganizationId = organization.Id,
                Kind = contact.Kind,
                Value = contact.Value.Trim(),
                SortOrder = order++
            });
        }
    }

    /// <summary>ИНН: 10 цифр у юридического лица, 12 — у физического; КПП: 9 символов у юридического лица.</summary>
    public static string? Validate(OrganizationRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return "Укажите наименование организации.";
        }

        if (!Enum.IsDefined(request.LegalForm))
        {
            return "Укажите вид лица: юридическое или физическое.";
        }

        var inn = (request.Inn ?? string.Empty).Trim();
        var innLength = request.LegalForm == LegalForm.Legal ? 10 : 12;

        if (inn.Length != innLength || !inn.All(char.IsAsciiDigit))
        {
            return request.LegalForm == LegalForm.Legal
                ? "ИНН юридического лица должен состоять из 10 цифр."
                : "ИНН физического лица должен состоять из 12 цифр.";
        }

        var kpp = (request.Kpp ?? string.Empty).Trim();

        if (request.LegalForm == LegalForm.Legal
            && (kpp.Length != 9 || !kpp.All(c => char.IsAsciiDigit(c) || c is >= 'A' and <= 'Z')))
        {
            return "КПП юридического лица должен состоять из 9 символов (цифры или заглавные латинские буквы).";
        }

        if (request.Contacts.Any(c => !Enum.IsDefined(c.Kind)))
        {
            return "Неизвестный вид контактной информации.";
        }

        return null;
    }
}
