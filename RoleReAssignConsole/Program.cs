// =============================================================================
//  MoverRolARaiz
//  Recrea en la unidad de negocio (UN) raíz un rol de seguridad que se creó en
//  una UN hija, copiando todos sus privilegios con el mismo nivel de acceso.
//
//  Un rol no se puede mover de UN, así que el script:
//    1. Localiza el rol origen y la UN raíz.
//    2. Lee los privilegios del rol origen (RetrieveRolePrivilegesRole).
//    3. Renombra el rol origen si el nuevo va a llamarse igual.
//    4. Crea el rol nuevo en la UN raíz y le aplica los privilegios
//       (ReplacePrivilegesRole).
//    5. Opcional: asigna el rol nuevo a los usuarios y equipos que tenían el
//       antiguo. No quita ni borra el rol antiguo: eso se hace a mano después
//       de comprobar que todo está bien.
//
//  Uso:
//    dotnet run
//  Con DryRun = true (valor por defecto) solo muestra lo que haría.
//  Al terminar un rol sin errores pregunta si se quiere procesar otro, sin
//  volver a conectar.
//  Probar primero en un entorno que no sea producción.
// =============================================================================

using Microsoft.Crm.Sdk.Messages;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using System.Linq.Expressions;
using System.Security.Principal;

// ----------------------------- CONFIGURACIÓN --------------------------------

// Pregunta un valor por consola. Si se deja vacío y hay valor por defecto, lo usa.
string Ask(string label, string? defaultValue = null)
{
    while (true)
    {
        Console.Write(defaultValue == null ? $"{label}: " : $"{label} [{defaultValue}]: ");
        string input = (Console.ReadLine() ?? "").Trim();
        if (input.Length > 0) return input;
        if (defaultValue != null) return defaultValue;
        Console.WriteLine("  Este valor es obligatorio.");
    }
}

// Evita que la ventana se cierre sola al terminar.
void Pause()
{
    Console.WriteLine();
    Console.Write("Pulsa Enter para cerrar...");
    Console.ReadLine();
}

// Login interactivo. Para un application user:
//   "AuthType=ClientSecret;Url=https://TUORG.crm4.dynamics.com;ClientId=...;ClientSecret=..."
string orgUrl = Ask("URL de la organización (ej. https://TUORG.crm[4/9].dynamics.com)").TrimEnd('/');
string appId = Ask("AppId", "51f81489-12ee-4a9e-aaae-a2591f45987d");   // AppId de ejemplo de Microsoft
string redirectUri = Ask("RedirectUri", "http://localhost");

string connectionString =
    "AuthType=OAuth;" +
    $"Url={orgUrl};" +
    $"AppId={appId};" +
    $"RedirectUri={redirectUri};" +
    "LoginPrompt=Auto";

// Solo hace falta si hay varios roles con ese nombre en distintas UN hijas.
string? sourceBusinessUnitName = null;

// El rol nuevo en la raíz se llama igual que el origen. Por eso el rol origen se
// renombra antes añadiéndole oldRoleSuffix.
string oldRoleSuffix = " (OLD)";

// true = no escribe nada, solo informa.
// Por defecto (Enter) simula.
bool dryRun = Ask("¿Simular sin modificar nada? (true = simular / false = ejecutar de verdad)", "true")
    .Equals("true", StringComparison.OrdinalIgnoreCase);

// true = asigna el rol nuevo a los usuarios y equipos que tienen el antiguo.
bool reassignUsersAndTeams = false;

// ------------------------------- CONEXIÓN -----------------------------------

using var service = new ServiceClient(connectionString);
if (!service.IsReady)
{
    Console.Error.WriteLine($"No se pudo conectar: {service.LastError}");
    Pause();
    return 1;
}
Console.WriteLine($"Conectado a {service.ConnectedOrgFriendlyName}");
if (dryRun) Console.WriteLine("*** MODO SIMULACIÓN: no se va a modificar nada ***");

// ------------------------------- HELPERS ------------------------------------

List<Entity> RetrieveAll(QueryExpression query)
{
    var result = new List<Entity>();
    query.PageInfo = new PagingInfo { PageNumber = 1, Count = 5000 };
    while (true)
    {
        EntityCollection page = service.RetrieveMultiple(query);
        result.AddRange(page.Entities);
        if (!page.MoreRecords) break;
        query.PageInfo.PageNumber++;
        query.PageInfo.PagingCookie = page.PagingCookie;
    }
    return result;
}

// El rol indicado más sus copias heredadas en las UN que cuelgan de la suya.
List<Entity> GetRoleFamily(Guid roleId)
{
    var query = new QueryExpression("role") { ColumnSet = new ColumnSet("name", "businessunitid") };
    var filter = new FilterExpression(LogicalOperator.Or);
    filter.AddCondition("roleid", ConditionOperator.Equal, roleId);
    filter.AddCondition("parentrootroleid", ConditionOperator.Equal, roleId);
    query.Criteria.AddFilter(filter);
    return RetrieveAll(query);
}

RolePrivilege[] GetPrivileges(Guid roleId)
{
    var response = (RetrieveRolePrivilegesRoleResponse)service.Execute(
        new RetrieveRolePrivilegesRoleRequest { RoleId = roleId });
    return response.RolePrivileges;
}

Guid BusinessUnitOf(Entity role) => role.GetAttributeValue<EntityReference>("businessunitid").Id;

// ------------------------------- UN RAÍZ ------------------------------------
// Se obtiene una sola vez y se reutiliza para todos los roles.

var rootQuery = new QueryExpression("businessunit") { ColumnSet = new ColumnSet("name") };
rootQuery.Criteria.AddCondition("parentbusinessunitid", ConditionOperator.Null);
Entity? rootBuOrNull = RetrieveAll(rootQuery).FirstOrDefault();
if (rootBuOrNull == null)
{
    Console.Error.WriteLine("No se ha encontrado la unidad de negocio raíz.");
    Pause();
    return 1;
}
Entity rootBu = rootBuOrNull;
Console.WriteLine($"UN raíz: {rootBu.GetAttributeValue<string>("name")}");

// ------------------------- PROCESAR UN ROL (TODA LA LÓGICA) ------------------
// Devuelve true si todo ha ido bien y false si ha habido algún error.

bool ProcessRole(string roleName)
{
    string newRoleName = roleName;

    // --------------------------- 1. ROL ORIGEN ---------------------------------

    // parentroleid nulo = rol "original", no una copia heredada de otra UN.
    var sourceQuery = new QueryExpression("role") { ColumnSet = new ColumnSet("name", "businessunitid") };
    sourceQuery.Criteria.AddCondition("name", ConditionOperator.Equal, roleName);
    sourceQuery.Criteria.AddCondition("parentroleid", ConditionOperator.Null);

    List<Entity> candidates = RetrieveAll(sourceQuery)
        .Where(r => BusinessUnitOf(r) != rootBu.Id)
        .Where(r => sourceBusinessUnitName == null ||
                    string.Equals(r.GetAttributeValue<EntityReference>("businessunitid").Name,
                                  sourceBusinessUnitName, StringComparison.OrdinalIgnoreCase))
        .ToList();

    if (candidates.Count == 0)
    {
        Console.Error.WriteLine($"No hay ningún rol '{roleName}' creado fuera de la UN raíz.");
        return false;
    }
    if (candidates.Count > 1)
    {
        Console.Error.WriteLine($"Hay varios roles '{roleName}'. Indica sourceBusinessUnitName:");
        foreach (Entity c in candidates)
            Console.Error.WriteLine($"  - UN '{c.GetAttributeValue<EntityReference>("businessunitid").Name}' ({c.Id})");
        return false;
    }

    Entity sourceRole = candidates[0];
    Console.WriteLine($"Rol origen: '{roleName}' en la UN " +
                      $"'{sourceRole.GetAttributeValue<EntityReference>("businessunitid").Name}' ({sourceRole.Id})");

    // ¿Ya existe en la raíz un rol con el nombre de destino?
    var existsQuery = new QueryExpression("role") { ColumnSet = new ColumnSet("name") };
    existsQuery.Criteria.AddCondition("name", ConditionOperator.Equal, newRoleName);
    existsQuery.Criteria.AddCondition("businessunitid", ConditionOperator.Equal, rootBu.Id);
    if (RetrieveAll(existsQuery).Count > 0)
    {
        Console.Error.WriteLine($"Ya existe un rol '{newRoleName}' en la UN raíz.");
        return false;
    }

    // ---------------------------- 2. PRIVILEGIOS -------------------------------

    RolePrivilege[] sourcePrivileges = GetPrivileges(sourceRole.Id);
    Console.WriteLine($"Privilegios a copiar: {sourcePrivileges.Length}");

    // Solo id y nivel de acceso: la UN que viene en la respuesta es la del rol origen.
    RolePrivilege[] newPrivileges = sourcePrivileges
        .Select(p => new RolePrivilege { PrivilegeId = p.PrivilegeId, Depth = p.Depth })
        .ToArray();

    // ----------------- 3. ASIGNACIONES ACTUALES DEL ROL ANTIGUO ----------------

    List<Entity> oldFamily = GetRoleFamily(sourceRole.Id);
    object[] oldFamilyIds = oldFamily.Select(r => (object)r.Id).ToArray();

    var userRolesQuery = new QueryExpression("systemuserroles") { ColumnSet = new ColumnSet("systemuserid", "roleid") };
    userRolesQuery.Criteria.AddCondition(new ConditionExpression("roleid", ConditionOperator.In, oldFamilyIds));
    List<Entity> userAssignments = RetrieveAll(userRolesQuery);

    var teamRolesQuery = new QueryExpression("teamroles") { ColumnSet = new ColumnSet("teamid", "roleid") };
    teamRolesQuery.Criteria.AddCondition(new ConditionExpression("roleid", ConditionOperator.In, oldFamilyIds));
    List<Entity> teamAssignments = RetrieveAll(teamRolesQuery);

    Console.WriteLine($"El rol antiguo está asignado a {userAssignments.Count} usuario(s) y {teamAssignments.Count} equipo(s).");

    if (dryRun)
    {
        Console.WriteLine();
        Console.WriteLine("Simulación terminada. Con dryRun = false se haría lo siguiente:");
        if (newRoleName == roleName)
            Console.WriteLine($"  - Renombrar el rol origen a '{roleName + oldRoleSuffix}'.");
        Console.WriteLine($"  - Crear el rol '{newRoleName}' en la UN raíz con {newPrivileges.Length} privilegios.");
        if (reassignUsersAndTeams)
            Console.WriteLine($"  - Asignar el rol nuevo a {userAssignments.Count} usuario(s) y {teamAssignments.Count} equipo(s).");
        return true;
    }

    // -------------------- 4. RENOMBRAR EL ANTIGUO Y CREAR EL NUEVO ---------------

    if (newRoleName == roleName)
    {
        var rename = new Entity("role", sourceRole.Id) { ["name"] = roleName + oldRoleSuffix };
        service.Update(rename);
        Console.WriteLine($"Rol origen renombrado a '{roleName + oldRoleSuffix}'.");
    }

    var newRole = new Entity("role")
    {
        ["name"] = newRoleName,
        ["businessunitid"] = new EntityReference("businessunit", rootBu.Id)
    };
    Guid newRoleId = service.Create(newRole);
    Console.WriteLine($"Rol '{newRoleName}' creado en la UN raíz ({newRoleId}).");

    service.Execute(new ReplacePrivilegesRoleRequest { RoleId = newRoleId, Privileges = newPrivileges });

    // Comprobación: mismos privilegios y mismo nivel en origen y destino.
    var created = GetPrivileges(newRoleId).ToDictionary(p => p.PrivilegeId, p => p.Depth);
    List<RolePrivilege> differences = sourcePrivileges
        .Where(p => !created.TryGetValue(p.PrivilegeId, out PrivilegeDepth depth) || depth != p.Depth)
        .ToList();

    bool success = true;
    if (differences.Count == 0 && created.Count == sourcePrivileges.Length)
    {
        Console.WriteLine($"Privilegios copiados y verificados: {created.Count}.");
    }
    else
    {
        success = false;
        Console.WriteLine($"ATENCIÓN: origen {sourcePrivileges.Length} privilegios, destino {created.Count}. Diferencias:");
        foreach (RolePrivilege d in differences)
            Console.WriteLine($"  - {d.PrivilegeId} (nivel en origen: {d.Depth})");
    }

    // -------------------- 5. REASIGNAR USUARIOS Y EQUIPOS ------------------------

    if (!reassignUsersAndTeams)
    {
        Console.WriteLine("Reasignación omitida (reassignUsersAndTeams = false).");
        return success;
    }

    // Cada asignación del rol antiguo se sustituye por la copia del rol nuevo que
    // vive en la misma UN que la copia antigua.
    Dictionary<Guid, Guid> oldRoleBu = oldFamily.ToDictionary(r => r.Id, BusinessUnitOf);
    Dictionary<Guid, Guid> newRoleByBu = GetRoleFamily(newRoleId).ToDictionary(BusinessUnitOf, r => r.Id);

    int ok = 0, failed = 0;

    void Assign(string entityName, string idAttribute, string relationship, List<Entity> assignments)
    {
        foreach (Entity a in assignments)
        {
            Guid targetId = a.GetAttributeValue<Guid>(idAttribute);
            Guid oldRoleId = a.GetAttributeValue<Guid>("roleid");
            try
            {
                Guid newRoleCopyId = newRoleByBu[oldRoleBu[oldRoleId]];
                service.Associate(
                    entityName,
                    targetId,
                    new Relationship(relationship),
                    new EntityReferenceCollection { new EntityReference("role", newRoleCopyId) });
                ok++;
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"  No se pudo asignar a {entityName} {targetId}: {ex.Message}");
            }
        }
    }

    Assign("systemuser", "systemuserid", "systemuserroles_association", userAssignments);
    Assign("team", "teamid", "teamroles_association", teamAssignments);

    Console.WriteLine($"Asignaciones correctas: {ok}. Con error: {failed}.");
    Console.WriteLine("El rol antiguo sigue asignado y sin borrar: revísalo y elimínalo a mano cuando esté todo comprobado.");
    return success && failed == 0;
}

// ------------------------- BUCLE PRINCIPAL (MISMA CONEXIÓN) ------------------

bool lastSucceeded;
while (true)
{
    Console.WriteLine();
    string roleName = Ask("Nombre exacto del rol origen");

    try
    {
        lastSucceeded = ProcessRole(roleName);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Error inesperado: {ex.Message}");
        lastSucceeded = false;
    }
    if (!lastSucceeded) Console.WriteLine("Este rol ha terminado con errores (ver mensajes arriba).");

    Console.WriteLine();
    bool another = Ask("¿Quieres cambiar otro rol? (true/false)", "false")
        .Equals("true", StringComparison.OrdinalIgnoreCase);
    if (!another) break;
}

Pause();
return lastSucceeded ? 0 : 1;
