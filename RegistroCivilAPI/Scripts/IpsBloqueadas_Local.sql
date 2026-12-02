/* Ejecutar en la base LOCAL RegistroCivil_Citas.
   Crea la tabla Ips_Bloqueadas para monitoreo anti-coyotes y bloqueo temporal de 24 horas. */
IF DB_NAME() <> N'RegistroCivil_Citas'
    THROW 51010, 'Seguridad: selecciona la base local RegistroCivil_Citas antes de ejecutar.', 1;

SET XACT_ABORT ON;
BEGIN TRANSACTION;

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

COMMIT TRANSACTION;
GO
