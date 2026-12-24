namespace PhSchool.Module.Features.Staff.List;

/// <summary>Somebody who works here. <c>Roles</c> are the names of what they hold in this school.</summary>
internal sealed record StaffMember(Guid UserId, string DisplayName, IReadOnlyList<string> Roles);
