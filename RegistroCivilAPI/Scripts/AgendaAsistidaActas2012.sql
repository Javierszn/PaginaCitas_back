-- Actualización incremental del portal de citas para SQL Server 2012.
-- Ejecutar con RegistroCivil_Citas seleccionada, después de un respaldo completo.
IF DB_NAME() <> N'RegistroCivil_Citas'
    THROW 51000, N'Selecciona la base RegistroCivil_Citas en SSMS.', 1;

SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ARITHABORT ON;
BEGIN TRY
 BEGIN TRANSACTION;

 IF COL_LENGTH(N'dbo.Tramites', N'id_sede') IS NULL
    THROW 51001, N'Falta el catálogo por sede de la versión anterior. Revisa la base antes de continuar.', 1;

 IF COL_LENGTH(N'dbo.Tramites', N'hora_apertura') IS NULL
    ALTER TABLE dbo.Tramites ADD hora_apertura time NULL;
 IF COL_LENGTH(N'dbo.Tramites', N'hora_cierre') IS NULL
    ALTER TABLE dbo.Tramites ADD hora_cierre time NULL;

 IF COL_LENGTH(N'dbo.Usuarios_Internos', N'IntentosFallidos') IS NULL
    ALTER TABLE dbo.Usuarios_Internos ADD IntentosFallidos int NOT NULL DEFAULT (0);
 IF COL_LENGTH(N'dbo.Usuarios_Internos', N'BloqueadoHasta') IS NULL
    ALTER TABLE dbo.Usuarios_Internos ADD BloqueadoHasta datetime NULL;

 IF OBJECT_ID(N'dbo.Ips_Bloqueadas', N'U') IS NULL
 BEGIN
     CREATE TABLE dbo.Ips_Bloqueadas (
         id_bloqueo INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
         ip_origen VARCHAR(50) NOT NULL,
         id_sede INT NULL,
         motivo VARCHAR(255) NOT NULL,
         bloqueado_por VARCHAR(50) NOT NULL,
         fecha_bloqueo DATETIME NOT NULL,
         fecha_expiracion DATETIME NOT NULL,
         activo BIT NOT NULL CONSTRAINT DF_Ips_Bloqueadas_Activo DEFAULT (1),
         fecha_desbloqueo DATETIME NULL,
         desbloqueado_por VARCHAR(50) NULL,
         CONSTRAINT FK_Ips_Bloqueadas_Sedes FOREIGN KEY (id_sede) REFERENCES dbo.Sedes(id_sede)
     );

     CREATE INDEX IX_Ips_Bloqueadas_Ip_Activo ON dbo.Ips_Bloqueadas (ip_origen, activo, fecha_expiracion);
 END

 IF OBJECT_ID(N'dbo.Avisos_Globales', N'U') IS NULL
    CREATE TABLE dbo.Avisos_Globales (
        id_aviso int IDENTITY(1,1) PRIMARY KEY,
        titulo varchar(100) NOT NULL,
        mensaje varchar(max) NOT NULL,
        activo bit NULL DEFAULT (1),
        imagen_url varchar(500) NULL
    );

 IF COL_LENGTH(N'dbo.Citas', N'fecha_limite_resolucion_inhabil') IS NULL
    ALTER TABLE dbo.Citas ADD fecha_limite_resolucion_inhabil datetime NULL;

 IF NOT EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'dbo.Citas') AND name = N'CHK_EstatusCitas'
      AND CHARINDEX(N'CANCELADA_INHABIL', definition) > 0
      AND CHARINDEX(N'PRESENCIAL_PENDIENTE', definition) > 0
 )
 BEGIN
    IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID(N'dbo.Citas') AND name = N'CHK_EstatusCitas')
       ALTER TABLE dbo.Citas DROP CONSTRAINT CHK_EstatusCitas;

    UPDATE dbo.Citas SET estatus = 'NO_ASISTIO' WHERE estatus = 'NO_CONFIRMADA';

    ALTER TABLE dbo.Citas WITH CHECK ADD CONSTRAINT CHK_EstatusCitas
       CHECK (estatus IN ('PROGRAMADA','CONFIRMADA','ATENDIDA','CANCELADA','NO_ASISTIO',
                          'REPROGRAMADA','CANCELADA_INHABIL','PRESENCIAL_PENDIENTE'));
 END;

 UPDATE dbo.Sedes SET nombre = N'Oficina Enlace Rioverde - Zona Media'
 WHERE municipio = N'Rioverde' AND nombre = N'Oficina Enlace Rioverde - Zona Sur';

 IF COL_LENGTH('dbo.Citas','correo_cita') IS NULL
 BEGIN
   ALTER TABLE dbo.Citas ADD correo_cita nvarchar(100) NULL;
   EXEC(N'UPDATE c SET correo_cita=p.correo FROM dbo.Citas c JOIN dbo.Ciudadanos p ON p.id_ciudadano=c.id_ciudadano');
 END;
 DECLARE @nuevo nvarchar(150)=N'Expedición de actas certificadas del estado',
         @original nvarchar(150)=N'Expedición de Actas Certificadas (Ventanilla Exprés)',
         @busqueda nvarchar(150)=N'Búsqueda de Actas del Estado Civil de las Personas';
 IF NOT EXISTS (SELECT 1 FROM dbo.Roles WITH (UPDLOCK,HOLDLOCK) WHERE nombre_rol=N'Informes-Agendador')
   INSERT dbo.Roles(nombre_rol) VALUES(N'Informes-Agendador');

 SELECT id_tramite,id_sede,id_categoria,nombre_tramite,
   CASE WHEN nombre_tramite=@busqueda THEN 0 ELSE 1 END AS principal
 INTO #catalogo FROM dbo.Tramites WITH (UPDLOCK,HOLDLOCK)
 WHERE nombre_tramite IN (@original,@busqueda,@nuevo);
 IF NOT EXISTS (SELECT 1 FROM #catalogo) OR EXISTS
 (SELECT 1 FROM #catalogo GROUP BY id_sede,id_categoria HAVING SUM(principal)<>1)
   THROW 50001,N'Revisar catálogo. Se requiere un trámite principal por sede y categoría.',1;

 SELECT b.id_tramite anterior,a.id_tramite destino INTO #mapa
 FROM #catalogo b JOIN #catalogo a ON a.id_categoria=b.id_categoria
 AND (a.id_sede=b.id_sede OR (a.id_sede IS NULL AND b.id_sede IS NULL))
 WHERE b.principal=0 AND a.principal=1;

 -- Guardar las filas originales y las referencias para una revisión posterior.
 IF OBJECT_ID('dbo.RespaldoTramitesActas202612','U') IS NULL
   SELECT t.*, ISNULL(m.destino,t.id_tramite) AS destino INTO dbo.RespaldoTramitesActas202612
   FROM dbo.Tramites t JOIN #catalogo x ON x.id_tramite=t.id_tramite LEFT JOIN #mapa m ON m.anterior=t.id_tramite;
 IF OBJECT_ID('dbo.RespaldoFoliosActas202612','U') IS NULL
   SELECT c.id_cita,c.id_tramite,m.destino INTO dbo.RespaldoFoliosActas202612
   FROM dbo.Citas c JOIN #mapa m ON m.anterior=c.id_tramite;
 UPDATE c SET id_tramite=m.destino FROM dbo.Citas c JOIN #mapa m ON m.anterior=c.id_tramite;
 DELETE t FROM dbo.Tramites t JOIN #mapa m ON m.anterior=t.id_tramite;
 UPDATE dbo.Tramites SET nombre_tramite=@nuevo,
 descripcion=N'Búsqueda y expedición de copias certificadas de actas del Registro Civil del Estado. Incluye nacimiento, matrimonio, divorcio, defunción, adopción, reconocimiento, inscripciones y sentencias judiciales.'
 WHERE nombre_tramite=@original;
 DROP TABLE #mapa;
 DROP TABLE #catalogo;
 COMMIT;

 SELECT id_rol, nombre_rol FROM dbo.Roles WHERE nombre_rol = N'Informes-Agendador';
 SELECT id_sede, nombre FROM dbo.Sedes WHERE municipio = N'Rioverde';
 SELECT id_sede, id_tramite, nombre_tramite, costo, activo FROM dbo.Tramites
 WHERE nombre_tramite = @nuevo ORDER BY id_sede;
END TRY
BEGIN CATCH
 IF @@TRANCOUNT>0 ROLLBACK;
 THROW;
END CATCH;
