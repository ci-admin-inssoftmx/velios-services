-- ============================================================================
-- Índices de rendimiento para el portal de proveedores
-- Fecha: 2026-11-30
--
-- Contexto:
--   La mayoría de las tablas de tareas solo tenían el índice clustered de su
--   PK. Las consultas del portal filtran por ProveedorId/SupervisorId/
--   TrabajadorId, buscan por TaskCode y cargan hijos por TareaId, así que en
--   producción (con volumen) terminan en scans.
--
-- El script es idempotente: se puede ejecutar varias veces sin error.
-- Reversible: al final del archivo hay los DROP correspondientes.
-- ============================================================================

SET NOCOUNT ON;

-- Opciones requeridas por CREATE INDEX (sqlcmd las deja en OFF por defecto).
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
GO

-- ---------------------------------------------------------------------------
-- tb_Tareas: filtros del listado y búsqueda por código
-- ---------------------------------------------------------------------------
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_tb_Tareas_ProveedorId' AND object_id = OBJECT_ID('dbo.tb_Tareas'))
    CREATE NONCLUSTERED INDEX IX_tb_Tareas_ProveedorId
        ON dbo.tb_Tareas (ProveedorId, IsDeleted);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_tb_Tareas_SupervisorId' AND object_id = OBJECT_ID('dbo.tb_Tareas'))
    CREATE NONCLUSTERED INDEX IX_tb_Tareas_SupervisorId
        ON dbo.tb_Tareas (SupervisorId, IsDeleted);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_tb_Tareas_TrabajadorId' AND object_id = OBJECT_ID('dbo.tb_Tareas'))
    CREATE NONCLUSTERED INDEX IX_tb_Tareas_TrabajadorId
        ON dbo.tb_Tareas (TrabajadorId, IsDeleted);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_tb_Tareas_TaskCode' AND object_id = OBJECT_ID('dbo.tb_Tareas'))
    CREATE NONCLUSTERED INDEX IX_tb_Tareas_TaskCode
        ON dbo.tb_Tareas (TaskCode)
        INCLUDE (IsDeleted);
GO

-- ---------------------------------------------------------------------------
-- Hijos de la tarea: el detalle carga todo por TareaId
-- ---------------------------------------------------------------------------
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_tb_TareaEvidencias_TareaId' AND object_id = OBJECT_ID('dbo.tb_TareaEvidencias'))
    CREATE NONCLUSTERED INDEX IX_tb_TareaEvidencias_TareaId
        ON dbo.tb_TareaEvidencias (TareaId)
        INCLUDE (RutaId, Tipo, DateCreated);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_tb_TareaEvidencias_RutaId' AND object_id = OBJECT_ID('dbo.tb_TareaEvidencias'))
    CREATE NONCLUSTERED INDEX IX_tb_TareaEvidencias_RutaId
        ON dbo.tb_TareaEvidencias (RutaId, DateCreated)
        WHERE RutaId IS NOT NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_tb_TareaObservaciones_TareaId' AND object_id = OBJECT_ID('dbo.tb_TareaObservaciones'))
    CREATE NONCLUSTERED INDEX IX_tb_TareaObservaciones_TareaId
        ON dbo.tb_TareaObservaciones (TareaId);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_tb_TareaTimeline_TareaId' AND object_id = OBJECT_ID('dbo.tb_TareaTimeline'))
    CREATE NONCLUSTERED INDEX IX_tb_TareaTimeline_TareaId
        ON dbo.tb_TareaTimeline (TareaId);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_tb_GastosTarea_IdTarea' AND object_id = OBJECT_ID('dbo.tb_GastosTarea'))
    CREATE NONCLUSTERED INDEX IX_tb_GastosTarea_IdTarea
        ON dbo.tb_GastosTarea (IdTarea);
GO

-- ---------------------------------------------------------------------------
-- Rutas y asistencia
-- Nota: tb_TareaRuta (TareaId, Estado), tb_TareaRutaEsperada (TareaId, Orden)
-- y tb_AsistenciaRegistros (TrabajadorId, Fecha) ya existen en la base con
-- otros nombres; aquí solo se agregan los que faltaban.
-- ---------------------------------------------------------------------------
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_tb_TareaRuta_TareaId_Id' AND object_id = OBJECT_ID('dbo.tb_TareaRuta'))
    CREATE NONCLUSTERED INDEX IX_tb_TareaRuta_TareaId_Id
        ON dbo.tb_TareaRuta (TareaId, Id DESC);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_tb_TareaRutaTrazadoCache_RutaId_Tipo' AND object_id = OBJECT_ID('dbo.tb_TareaRutaTrazadoCache'))
    CREATE NONCLUSTERED INDEX IX_tb_TareaRutaTrazadoCache_RutaId_Tipo
        ON dbo.tb_TareaRutaTrazadoCache (RutaId, Tipo);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_tb_AsistenciaRegistros_TareaId' AND object_id = OBJECT_ID('dbo.tb_AsistenciaRegistros'))
    CREATE NONCLUSTERED INDEX IX_tb_AsistenciaRegistros_TareaId
        ON dbo.tb_AsistenciaRegistros (TareaId);
GO

-- ============================================================================
-- Reversión (ejecutar solo si se necesita deshacer):
--
-- DROP INDEX IX_tb_Tareas_ProveedorId ON dbo.tb_Tareas;
-- DROP INDEX IX_tb_Tareas_SupervisorId ON dbo.tb_Tareas;
-- DROP INDEX IX_tb_Tareas_TrabajadorId ON dbo.tb_Tareas;
-- DROP INDEX IX_tb_Tareas_TaskCode ON dbo.tb_Tareas;
-- DROP INDEX IX_tb_TareaEvidencias_TareaId ON dbo.tb_TareaEvidencias;
-- DROP INDEX IX_tb_TareaEvidencias_RutaId ON dbo.tb_TareaEvidencias;
-- DROP INDEX IX_tb_TareaObservaciones_TareaId ON dbo.tb_TareaObservaciones;
-- DROP INDEX IX_tb_TareaTimeline_TareaId ON dbo.tb_TareaTimeline;
-- DROP INDEX IX_tb_GastosTarea_IdTarea ON dbo.tb_GastosTarea;
-- DROP INDEX IX_tb_TareaRuta_TareaId_Id ON dbo.tb_TareaRuta;
-- DROP INDEX IX_tb_AsistenciaRegistros_TareaId ON dbo.tb_AsistenciaRegistros;
-- (los índices que ya existían no se tocan)
-- ============================================================================
