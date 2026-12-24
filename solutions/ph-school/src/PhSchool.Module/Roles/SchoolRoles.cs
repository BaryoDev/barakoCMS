using barakoCMS.Models;

namespace PhSchool.Module.Roles;

/// <summary>The roles every school starts with. They are shared by all schools; who holds one is decided per school.</summary>
public static class SchoolRoles
{
    public static readonly SeededRole Registrar = new(Guid.Parse("7b1f0c10-52a4-4c0e-9d0a-5c4001000001"), "School Registrar");
    public static readonly SeededRole Cashier = new(Guid.Parse("7b1f0c10-52a4-4c0e-9d0a-5c4001000002"), "School Cashier");
    public static readonly SeededRole Teacher = new(Guid.Parse("7b1f0c10-52a4-4c0e-9d0a-5c4001000003"), "Teacher");
    public static readonly SeededRole Principal = new(Guid.Parse("7b1f0c10-52a4-4c0e-9d0a-5c4001000004"), "School Principal");
    public static readonly SeededRole Auditor = new(Guid.Parse("7b1f0c10-52a4-4c0e-9d0a-5c4001000005"), "School Auditor");
    public static readonly SeededRole HealthOfficer = new(Guid.Parse("7b1f0c10-52a4-4c0e-9d0a-5c4001000006"), "School Health Officer");
}
