namespace Mailto.Core.Tests;

public class LocalStoreTests
{
    internal static byte[] Raw(string subject, string id, string body = "Hola") =>
        T.Raw($"From: Ana <ana@ejemplo.es>\nTo: yo@ejemplo.es\nSubject: {subject}\nMessage-ID: <{id}>\nDate: Mon, 02 Mar 2026 10:00:00 +0000\n\n{body}\n");
    private static List<MessageSummary> In(MailStore s, long folder) => s.Messages(new MessageQuery(new Scope.InFolder(folder)));

    private static (MailService, MailStore, Folder Inbox, List<long>) Make(int n = 3)
    {
        var service = new MailService(T.Dir(), new MemorySecrets(), offline: true);
        var s = service.Store;
        s.Save(T.Account());
        s.SyncFolderList("a", [new("INBOX", "INBOX", "/", FolderRole.Inbox, true), new("Trash", "Trash", "/", FolderRole.Trash, true)]);
        var inbox = s.Folder("a", FolderRole.Inbox)!;
        var ids = s.Insert([.. Enumerable.Range(1, n).Select(i => T.Msg((uint)i, $"Asunto {i}", flags: MessageFlags.Flagged))], inbox);
        for (var i = 1; i <= n; i++) s.SaveBody(ids[i - 1], Raw($"Asunto {i}", $"m{i}@x", $"cuerpo{i}"));
        return (service, s, inbox, ids);
    }

    [Fact] public void NoEsUnaCuentaVisible()
    {
        var (_, s, _, _) = Make();
        Assert.Equal(["a"], s.Accounts().Select(a => a.Id));
        s.DeleteAccount("local");
        Assert.Equal([FolderRole.Trash], s.Folders("local").Select(f => f.Role));
    }

    [Fact] public void Carpetas()
    {
        var (_, s, _, _) = Make();
        var a = s.CreateLocalFolder("Clientes & más"); var b = s.CreateLocalFolder("2025", a);
        Assert.Equal(a.Path, b.ParentPath);
        Assert.Throws<MailException>(() => s.CreateLocalFolder("2025", a));
        foreach (var bad in new[] { "", "a/b", "#papelera" }) Assert.Throws<MailException>(() => s.CreateLocalFolder(bad));
        s.RenameLocalFolder(a, "Antiguos");
        Assert.Equal("Antiguos/2025", s.Folder(b.Id)!.Path);
        Assert.Equal(b.Id, s.LocalFolder(["Antiguos", "2025"]).Id);
        Assert.Equal("2024", s.LocalFolder(["Antiguos", "2024"]).Name);
    }

    [Fact] public async Task GuardaEnteroYBorraDelServidorDespues()
    {
        var (service, s, inbox, ids) = Make();
        var f = s.CreateLocalFolder("Archivo 2026");
        var r = await service.StashAsync(ids, f, TimeSpan.Zero);
        Assert.True(r is { Saved: 3, Failure: null, Ops.Count: 1 });
        var kept = In(s, f.Id);
        Assert.Equal(3, kept.Count);
        Assert.All(kept, m => Assert.True(m.IsFlagged && m.HasBody && m.IsLocal()));
        var one = kept.Single(m => m.Subject == "Asunto 2");
        Assert.Equal(Raw("Asunto 2", "m2@x", "cuerpo2"), s.Body(one.Id));
        Assert.Empty(In(s, inbox.Id));
        // En el servidor es un borrado definitivo, con los UID correctos.
        var p = Assert.Single(s.Pending("a"));
        Assert.Equal([1u, 2u, 3u], p.Uids.Order());
        Assert.Equal(PendingKind.Stash, p.Op.Kind);
        Assert.Equal(kept.Select(m => m.Id).Order(), p.Op.Copies!.Order());
        Assert.True(s.Begin(p)); s.Finish(p);
        Assert.NotNull(s.Body(one.Id));
        Assert.Equal(["Asunto 3"], s.Messages(new MessageQuery(new Scope.Everything()) { Search = "cuerpo3" }).Select(m => m.Subject));
        // Los cambios de aquí no se envían a ningún sitio, y quitar la cuenta no toca el almacén.
        service.SetFlags([one.Id], true, MessageFlags.Seen);
        Assert.Empty(s.Pending("local"));
        s.DeleteAccount("a");
        Assert.Equal(3, In(s, f.Id).Count);
        Assert.NotNull(s.Body(one.Id));
    }

    [Fact] public async Task Deshacer()
    {
        var (service, s, inbox, ids) = Make();
        var f = s.CreateLocalFolder("Local");
        service.Undo((await service.StashAsync([ids[0]], f, TimeSpan.FromMinutes(1))).Ops);
        Assert.Empty(In(s, f.Id));
        Assert.Equal(3, In(s, inbox.Id).Count);
        Assert.NotNull(s.Body(ids[0]));
        // Una vez empezado el borrado en el servidor, la copia es la única: ya no se deshace.
        var again = await service.StashAsync([ids[0]], f, TimeSpan.Zero);
        Assert.True(s.Begin(Assert.Single(s.Pending("a"))));
        service.Undo(again.Ops);
        Assert.Single(In(s, f.Id));
    }

    [Fact] public async Task SinContenidoNoSeBorraNada()
    {
        var (service, s, inbox, _) = Make(1);
        var f = s.CreateLocalFolder("Local");
        // Uno sin descargar y otro cuyo archivo no es el suyo.
        var more = s.Insert([T.Msg(8, "Sin bajar"), T.Msg(9, "Cambiado", id: "nueve@x")], inbox);
        s.SaveBody(more[1], Raw("Otro", "ajeno@x"));
        Assert.True(await service.StashAsync([more[1]], f, TimeSpan.Zero) is { Saved: 0, Failed: 1, Failure: not null });
        Assert.True(await service.StashAsync([more[0]], f, TimeSpan.Zero) is { Saved: 0, Failure: not null });
        Assert.Equal(3, In(s, inbox.Id).Count);
        Assert.Empty(s.Pending("a"));
        Assert.Empty(In(s, f.Id));
    }

    [Fact] public async Task EntreCarpetasYPapelera()
    {
        var (service, s, _, ids) = Make();
        var a = s.CreateLocalFolder("A"); var b = s.CreateLocalFolder("B", a);
        await service.StashAsync(ids, a, TimeSpan.Zero);
        var mine = s.Ids(a.Id);
        var ops = (await service.StashAsync([mine[0]], b)).Ops;
        Assert.Equal([mine[0]], s.Ids(b.Id));
        service.Undo(ops);
        Assert.Equal(3, s.Ids(a.Id).Count);
        // Eliminar lleva a la papelera local; desde ella, es definitivo.
        service.Delete([mine[0]], undo: TimeSpan.Zero);
        var trash = s.Folder("local", FolderRole.Trash)!;
        Assert.Equal([mine[0]], s.Ids(trash.Id));
        service.Delete([mine[0]], undo: TimeSpan.Zero);
        await T.Eventually("papelera vacía", () => s.Message(mine[0]) is null);
        Assert.Null(s.Body(mine[0]));
        // Borrar una carpeta no destruye su correo.
        await service.StashAsync([mine[1]], b);
        await service.DeleteFolderAsync(a);
        Assert.Equal([FolderRole.Trash], s.Folders("local").Select(f => f.Role));
        Assert.Equal(2, s.Ids(trash.Id).Count);
        await Assert.ThrowsAsync<MailException>(() => service.MoveAsync([mine[1]], FolderRole.Archive));
    }

    [Fact] public void UnNumeroReutilizadoNoEnsenaOtroMensaje()
    {
        var (_, s, inbox, ids) = Make(1);
        s.SyncFolderList("a", [new("Otra", "Otra", "/", FolderRole.Other, true)]);
        var again = s.Insert([T.Msg(1, "Nuevo")], s.Folder("a", "Otra")!);
        Assert.Equal(ids[0], again[0]);
        Assert.Null(s.Body(again[0]));
    }

    [Fact] public void MboxIdaYVuelta()
    {
        byte[] odd = "Subject: x\r\nMessage-ID: <q@x>\r\n\r\nHola\r\n\r\nFrom aquí\r\n>From allá\r\n>>From más\r\n\r\n\r\n"u8.ToArray(), unix = "Subject: y\n\nsin salto final"u8.ToArray();
        (byte[] Raw, MessageFlags Flags)[] list = [(odd, MessageFlags.Seen), (Raw("A", "a@x"), MessageFlags.Flagged | MessageFlags.Answered), (unix, 0)];
        var file = new MemoryStream();
        foreach (var (raw, flags) in list) Mbox.Write(file, raw, flags, DateTimeOffset.UnixEpoch);
        file.Position = 0;
        var back = Mbox.Read(file).ToList();
        Assert.Equal(3, back.Count);
        Assert.Equal(odd, back[0].Raw); Assert.Equal(list[1].Raw, back[1].Raw); Assert.Equal([.. unix, 10], back[2].Raw);
        Assert.Equal(list.Select(x => x.Flags), back.Select(x => x.Flags));
        // De otro programa: conserva sus cabeceras y entra como leído.
        var other = Assert.Single(Mbox.Read(new MemoryStream("From - Mon Jan 01 00:00:00 2024\nX-Mozilla-Status: 0001\nSubject: z\n\nhola\n\n"u8.ToArray())));
        Assert.Equal("X-Mozilla-Status: 0001\nSubject: z\n\nhola\n"u8.ToArray(), other.Raw);
        Assert.Equal(MessageFlags.Seen, other.Flags);
    }

    [Fact] public async Task ExportarEImportar()
    {
        var (service, s, _, ids) = Make();
        var a = s.CreateLocalFolder("Obras: 2025"); var b = s.CreateLocalFolder("Norte", a);
        await service.StashAsync(ids.Take(2), a, TimeSpan.Zero);
        await service.StashAsync([ids[2]], b, TimeSpan.Zero);
        var dir = T.Dir();
        var (root, result) = LocalBackup.Export(s.LocalBranch(a), s, dir, "Copia");
        Assert.Equal(new BackupResult(3, 2), result);
        Assert.Equal("Copia (2)", Path.GetFileName(LocalBackup.Export([a], s, dir, "Copia").Path));
        var found = LocalBackup.Sources([root]);
        Assert.Equal(["Obras- 2025", "Obras- 2025/Norte"], found.Select(f => string.Join('/', f.Folder)).Order());

        var (_, other, _, _) = Make(1);
        Assert.Equal(new BackupResult(3, 2), LocalBackup.Import(found, other));
        Assert.Equal(new BackupResult(0, 2, 3), LocalBackup.Import(found, other));
        var m = Assert.Single(In(other, other.LocalFolder(["Obras- 2025", "Norte"]).Id));
        Assert.True(m.Subject == "Asunto 3" && m.IsFlagged);
        Assert.Equal(Raw("Asunto 3", "m3@x", "cuerpo3"), other.Body(m.Id));
    }

    [Fact] public void FuentesDeOtrosProgramas()
    {
        var d = T.Dir();
        void Put(string path, string text) { var p = Path.Combine(d, path); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); }
        Put("Mail/Clientes.mbox/mbox", "From x\n"); Put("Mail/Clientes.mbox/table_of_contents", "no");
        Put("Thunder/Facturas", "From x\n"); Put("Thunder/Facturas.msf", "no"); Put("Thunder/Facturas.sbd/2024", "From x\n");
        Put("Sueltos/uno.eml", "Subject: x\n\n");
        string[] Names(string p) => [.. LocalBackup.Sources([Path.Combine(d, p)]).Select(s => string.Join('/', s.Folder))];
        Assert.Equal(["Clientes"], Names("Mail"));
        Assert.Equal(["Clientes"], Names("Mail/Clientes.mbox"));
        Assert.Equal(["Facturas", "Facturas/2024"], Names("Thunder"));
        Assert.Equal(["Sueltos"], Names("Sueltos"));
        Assert.Equal(["Importados"], Names("Sueltos/uno.eml"));
    }
}
