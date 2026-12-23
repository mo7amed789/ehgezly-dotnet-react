/* ============================================================
   HISTORICAL REFERENCE ONLY - DO NOT RUN.
   This is the original V2.1 design specification (22 tables,
   SQL Server dialect). The shipped schema is SQLite, owned
   exclusively by EF Core migrations in
   backend/EhGezly.Api/Data/Migrations (44+ tables). Running
   this file builds an incomplete, incompatible database.
   Kept only to trace design intent (checks/uniques) that the
   EF model mirrors.
   ============================================================ */
/* ============================================================
   Eh Gezly - Database Design Specification v2.1 (SQL Server)
   Doctor-linked appointments, schedules + exceptions + sessions,
   per-doctor-clinic pricing, family patients, Roles/UserRoles,
   Specializations, status history, reviews, duration snapshot,
   session queue, rescheduling chain, pending-hold expiry,
   anti-double-booking indexes + transactional overlap guard.
   22 tables, 31 relationships. PascalCase, NVARCHAR (Arabic-safe).
   DayOfWeek: 0=Sunday .. 6=Saturday (.NET convention).
   ============================================================ */
SET XACT_ABORT ON;
GO

CREATE TABLE [Genders] (
    [GenderID] INT IDENTITY(1,1) NOT NULL,
    [GenderName] NVARCHAR(20) NOT NULL,
    [IsActive] BIT NOT NULL DEFAULT (1),
    CONSTRAINT [PK_Genders] PRIMARY KEY ([GenderID]),
    CONSTRAINT [UQ_Genders_GenderName] UNIQUE ([GenderName])
);
GO

CREATE TABLE [Roles] (
    [RoleID] INT IDENTITY(1,1) NOT NULL,
    [RoleName] NVARCHAR(50) NOT NULL,
    [Description] NVARCHAR(250) NULL,
    [IsActive] BIT NOT NULL DEFAULT (1),
    CONSTRAINT [PK_Roles] PRIMARY KEY ([RoleID]),
    CONSTRAINT [UQ_Roles_RoleName] UNIQUE ([RoleName])
);
GO

CREATE TABLE [Specializations] (
    [SpecializationID] INT IDENTITY(1,1) NOT NULL,
    [Name] NVARCHAR(100) NOT NULL,
    [Description] NVARCHAR(500) NULL,
    [IsActive] BIT NOT NULL DEFAULT (1),
    [CreatedAt] DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt] DATETIME2 NULL,
    CONSTRAINT [PK_Specializations] PRIMARY KEY ([SpecializationID]),
    CONSTRAINT [UQ_Specializations_Name] UNIQUE ([Name])
);
GO

CREATE TABLE [BookingStatuses] (
    [BookingStatusID] INT IDENTITY(1,1) NOT NULL,
    [StatusName] NVARCHAR(50) NOT NULL,
    [Description] NVARCHAR(250) NULL,
    [SortOrder] INT NOT NULL DEFAULT (0),
    [IsActive] BIT NOT NULL DEFAULT (1),
    CONSTRAINT [PK_BookingStatuses] PRIMARY KEY ([BookingStatusID]),
    CONSTRAINT [UQ_BookingStatuses_StatusName] UNIQUE ([StatusName])
);
GO

CREATE TABLE [PaymentMethods] (
    [PaymentMethodID] INT IDENTITY(1,1) NOT NULL,
    [MethodName] NVARCHAR(50) NOT NULL,
    [Description] NVARCHAR(250) NULL,
    [IsActive] BIT NOT NULL DEFAULT (1),
    CONSTRAINT [PK_PaymentMethods] PRIMARY KEY ([PaymentMethodID]),
    CONSTRAINT [UQ_PaymentMethods_MethodName] UNIQUE ([MethodName])
);
GO

CREATE TABLE [PaymentStatuses] (
    [PaymentStatusID] INT IDENTITY(1,1) NOT NULL,
    [StatusName] NVARCHAR(50) NOT NULL,
    [Description] NVARCHAR(250) NULL,
    [IsActive] BIT NOT NULL DEFAULT (1),
    CONSTRAINT [PK_PaymentStatuses] PRIMARY KEY ([PaymentStatusID]),
    CONSTRAINT [UQ_PaymentStatuses_StatusName] UNIQUE ([StatusName])
);
GO

CREATE TABLE [Users] (
    [UserID] INT IDENTITY(1,1) NOT NULL,
    [FullName] NVARCHAR(150) NOT NULL,
    [Phone] NVARCHAR(20) NOT NULL,
    [Email] NVARCHAR(254) NOT NULL,
    [PasswordHash] NVARCHAR(255) NOT NULL,
    [Address] NVARCHAR(500) NULL,
    [DateOfBirth] DATE NULL,
    [GenderID] INT NULL,
    [IsActive] BIT NOT NULL DEFAULT (1),
    [EmailConfirmed] BIT NOT NULL DEFAULT (0),
    [PhoneConfirmed] BIT NOT NULL DEFAULT (0),
    [LastLoginAt] DATETIME2 NULL,
    [CreatedAt] DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt] DATETIME2 NULL,
    CONSTRAINT [PK_Users] PRIMARY KEY ([UserID]),
    CONSTRAINT [UQ_Users_Phone] UNIQUE ([Phone]),
    CONSTRAINT [UQ_Users_Email] UNIQUE ([Email]),
    CONSTRAINT [FK_Users_Genders_GenderID] FOREIGN KEY ([GenderID]) REFERENCES [Genders] ([GenderID])
);
GO

CREATE TABLE [UserRoles] (
    [UserID] INT NOT NULL,
    [RoleID] INT NOT NULL,
    [AssignedAt] DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_UserRoles] PRIMARY KEY ([UserID], [RoleID]),
    CONSTRAINT [FK_UserRoles_Users_UserID] FOREIGN KEY ([UserID]) REFERENCES [Users] ([UserID]),
    CONSTRAINT [FK_UserRoles_Roles_RoleID] FOREIGN KEY ([RoleID]) REFERENCES [Roles] ([RoleID])
);
GO

CREATE TABLE [Doctors] (
    [DoctorID] INT IDENTITY(1,1) NOT NULL,
    [UserID] INT NOT NULL,
    [SpecializationID] INT NOT NULL,
    [Subtitle] NVARCHAR(200) NULL,
    [Achievement] NVARCHAR(1000) NULL,
    [PracticeStartDate] DATE NULL,
    [PhotoUrl] NVARCHAR(500) NULL,
    [IsActive] BIT NOT NULL DEFAULT (1),
    [CreatedAt] DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt] DATETIME2 NULL,
    CONSTRAINT [PK_Doctors] PRIMARY KEY ([DoctorID]),
    CONSTRAINT [UQ_Doctors_UserID] UNIQUE ([UserID]),
    CONSTRAINT [FK_Doctors_Users_UserID] FOREIGN KEY ([UserID]) REFERENCES [Users] ([UserID]),
    CONSTRAINT [FK_Doctors_Specializations_SpecializationID] FOREIGN KEY ([SpecializationID]) REFERENCES [Specializations] ([SpecializationID])
);
GO

CREATE TABLE [Patients] (
    [PatientID] INT IDENTITY(1,1) NOT NULL,
    [OwnerUserID] INT NULL,
    [FullName] NVARCHAR(150) NOT NULL,
    [DateOfBirth] DATE NULL,
    [GenderID] INT NULL,
    [RelationshipType] NVARCHAR(30) NULL,
    [Phone] NVARCHAR(20) NULL,
    [IsActive] BIT NOT NULL DEFAULT (1),
    [CreatedAt] DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt] DATETIME2 NULL,
    CONSTRAINT [PK_Patients] PRIMARY KEY ([PatientID]),
    CONSTRAINT [FK_Patients_Users_OwnerUserID] FOREIGN KEY ([OwnerUserID]) REFERENCES [Users] ([UserID]),
    CONSTRAINT [FK_Patients_Genders_GenderID] FOREIGN KEY ([GenderID]) REFERENCES [Genders] ([GenderID]),
    CONSTRAINT [CK_Patients_1] CHECK (OwnerUserID IS NOT NULL OR NULLIF(LTRIM(RTRIM(Phone)), N'') IS NOT NULL),
    CONSTRAINT [CK_Patients_2] CHECK (RelationshipType IS NULL OR RelationshipType IN (N'Self', N'Son', N'Daughter', N'Father', N'Mother', N'Spouse', N'Other'))
);
GO

CREATE TABLE [Receptionists] (
    [ReceptionistID] INT IDENTITY(1,1) NOT NULL,
    [UserID] INT NOT NULL,
    [IsActive] BIT NOT NULL DEFAULT (1),
    [CreatedAt] DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt] DATETIME2 NULL,
    CONSTRAINT [PK_Receptionists] PRIMARY KEY ([ReceptionistID]),
    CONSTRAINT [UQ_Receptionists_UserID] UNIQUE ([UserID]),
    CONSTRAINT [FK_Receptionists_Users_UserID] FOREIGN KEY ([UserID]) REFERENCES [Users] ([UserID])
);
GO

CREATE TABLE [Clinics] (
    [ClinicID] INT IDENTITY(1,1) NOT NULL,
    [Name] NVARCHAR(150) NOT NULL,
    [Address] NVARCHAR(500) NOT NULL,
    [Phone] NVARCHAR(20) NULL,
    [Email] NVARCHAR(254) NULL,
    [IsActive] BIT NOT NULL DEFAULT (1),
    [CreatedAt] DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt] DATETIME2 NULL,
    CONSTRAINT [PK_Clinics] PRIMARY KEY ([ClinicID])
);
GO

CREATE TABLE [DoctorClinics] (
    [DoctorID] INT NOT NULL,
    [ClinicID] INT NOT NULL,
    [ConsultationPrice] DECIMAL(10,2) NOT NULL,
    [ConsultationDurationMinutes] INT NOT NULL,
    [MaxPatientsPerDay] INT NULL,
    [IsActive] BIT NOT NULL DEFAULT (1),
    [CreatedAt] DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt] DATETIME2 NULL,
    CONSTRAINT [PK_DoctorClinics] PRIMARY KEY ([DoctorID], [ClinicID]),
    CONSTRAINT [FK_DoctorClinics_Doctors_DoctorID] FOREIGN KEY ([DoctorID]) REFERENCES [Doctors] ([DoctorID]),
    CONSTRAINT [FK_DoctorClinics_Clinics_ClinicID] FOREIGN KEY ([ClinicID]) REFERENCES [Clinics] ([ClinicID]),
    CONSTRAINT [CK_DoctorClinics_1] CHECK (ConsultationPrice >= 0),
    CONSTRAINT [CK_DoctorClinics_2] CHECK (ConsultationDurationMinutes > 0),
    CONSTRAINT [CK_DoctorClinics_3] CHECK (MaxPatientsPerDay IS NULL OR MaxPatientsPerDay > 0)
);
GO

CREATE TABLE [ClinicReceptionists] (
    [ClinicID] INT NOT NULL,
    [ReceptionistID] INT NOT NULL,
    [IsActive] BIT NOT NULL DEFAULT (1),
    [CreatedAt] DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt] DATETIME2 NULL,
    CONSTRAINT [PK_ClinicReceptionists] PRIMARY KEY ([ClinicID], [ReceptionistID]),
    CONSTRAINT [FK_ClinicReceptionists_Clinics_ClinicID] FOREIGN KEY ([ClinicID]) REFERENCES [Clinics] ([ClinicID]),
    CONSTRAINT [FK_ClinicReceptionists_Receptionists_ReceptionistID] FOREIGN KEY ([ReceptionistID]) REFERENCES [Receptionists] ([ReceptionistID])
);
GO

CREATE TABLE [DoctorSchedules] (
    [ScheduleID] INT IDENTITY(1,1) NOT NULL,
    [DoctorID] INT NOT NULL,
    [ClinicID] INT NOT NULL,
    [DayOfWeek] TINYINT NOT NULL,
    [StartTime] TIME NOT NULL,
    [EndTime] TIME NOT NULL,
    [SlotDurationMinutes] INT NOT NULL,
    [MaxPatients] INT NULL,
    [IsActive] BIT NOT NULL DEFAULT (1),
    [CreatedAt] DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt] DATETIME2 NULL,
    CONSTRAINT [PK_DoctorSchedules] PRIMARY KEY ([ScheduleID]),
    CONSTRAINT [FK_DoctorSchedules_DoctorClinics] FOREIGN KEY ([DoctorID], [ClinicID]) REFERENCES [DoctorClinics] ([DoctorID], [ClinicID]),
    CONSTRAINT [UQ_DoctorSchedules_Match] UNIQUE ([ScheduleID], [DoctorID], [ClinicID]),
    CONSTRAINT [CK_DoctorSchedules_1] CHECK (DayOfWeek BETWEEN 0 AND 6),
    CONSTRAINT [CK_DoctorSchedules_2] CHECK (EndTime > StartTime),
    CONSTRAINT [CK_DoctorSchedules_3] CHECK (SlotDurationMinutes > 0),
    CONSTRAINT [CK_DoctorSchedules_4] CHECK (MaxPatients IS NULL OR MaxPatients > 0)
);
GO

CREATE TABLE [DoctorScheduleExceptions] (
    [ExceptionID] INT IDENTITY(1,1) NOT NULL,
    [DoctorID] INT NOT NULL,
    [ClinicID] INT NOT NULL,
    [ExceptionDate] DATE NOT NULL,
    [StartTime] TIME NULL,
    [EndTime] TIME NULL,
    [IsAvailable] BIT NOT NULL DEFAULT (0),
    [Reason] NVARCHAR(500) NULL,
    [CreatedAt] DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt] DATETIME2 NULL,
    CONSTRAINT [PK_DoctorScheduleExceptions] PRIMARY KEY ([ExceptionID]),
    CONSTRAINT [FK_DoctorScheduleExceptions_DoctorClinics] FOREIGN KEY ([DoctorID], [ClinicID]) REFERENCES [DoctorClinics] ([DoctorID], [ClinicID]),
    CONSTRAINT [CK_DoctorScheduleExceptions_1] CHECK ((StartTime IS NULL AND EndTime IS NULL) OR (StartTime IS NOT NULL AND EndTime IS NOT NULL AND EndTime > StartTime))
);
GO

CREATE TABLE [DoctorSessions] (
    [SessionID] INT IDENTITY(1,1) NOT NULL,
    [DoctorID] INT NOT NULL,
    [ClinicID] INT NOT NULL,
    [ScheduleID] INT NULL,
    [SessionDate] DATE NOT NULL,
    [StartTime] TIME NOT NULL,
    [EndTime] TIME NOT NULL,
    [MaxPatients] INT NULL,
    [IsActive] BIT NOT NULL DEFAULT (1),
    [CreatedAt] DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt] DATETIME2 NULL,
    CONSTRAINT [PK_DoctorSessions] PRIMARY KEY ([SessionID]),
    CONSTRAINT [FK_DoctorSessions_DoctorClinics] FOREIGN KEY ([DoctorID], [ClinicID]) REFERENCES [DoctorClinics] ([DoctorID], [ClinicID]),
    CONSTRAINT [UQ_DoctorSessions_Match] UNIQUE ([SessionID], [DoctorID], [ClinicID], [SessionDate]),
    CONSTRAINT [FK_DoctorSessions_DoctorSchedules] FOREIGN KEY ([ScheduleID], [DoctorID], [ClinicID]) REFERENCES [DoctorSchedules] ([ScheduleID], [DoctorID], [ClinicID]),
    CONSTRAINT [CK_DoctorSessions_1] CHECK (EndTime > StartTime),
    CONSTRAINT [CK_DoctorSessions_2] CHECK (MaxPatients IS NULL OR MaxPatients > 0)
);
GO

CREATE TABLE [Appointments] (
    [AppointmentID] INT IDENTITY(1,1) NOT NULL,
    [DoctorID] INT NOT NULL,
    [ClinicID] INT NOT NULL,
    [PatientID] INT NOT NULL,
    [BookedByUserID] INT NOT NULL,
    [BookingStatusID] INT NOT NULL,
    [AppointmentDate] DATE NOT NULL,
    [AppointmentTime] TIME NOT NULL,
    [DurationMinutes] INT NOT NULL,
    [ConsultationPrice] DECIMAL(10,2) NOT NULL,
    [QueueNumber] INT NULL,
    [SessionID] INT NOT NULL,
    [RescheduledFromAppointmentID] INT NULL,
    [HoldExpiresAt] DATETIME2 NULL,
    [VisitReason] NVARCHAR(500) NULL,
    [Notes] NVARCHAR(MAX) NULL,
    [CreatedAt] DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt] DATETIME2 NULL,
    CONSTRAINT [PK_Appointments] PRIMARY KEY ([AppointmentID]),
    CONSTRAINT [FK_Appointments_DoctorClinics] FOREIGN KEY ([DoctorID], [ClinicID]) REFERENCES [DoctorClinics] ([DoctorID], [ClinicID]),
    CONSTRAINT [FK_Appointments_DoctorSessions] FOREIGN KEY ([SessionID], [DoctorID], [ClinicID], [AppointmentDate]) REFERENCES [DoctorSessions] ([SessionID], [DoctorID], [ClinicID], [SessionDate]),
    CONSTRAINT [FK_Appointments_Patients_PatientID] FOREIGN KEY ([PatientID]) REFERENCES [Patients] ([PatientID]),
    CONSTRAINT [FK_Appointments_Users_BookedByUserID] FOREIGN KEY ([BookedByUserID]) REFERENCES [Users] ([UserID]),
    CONSTRAINT [FK_Appointments_BookingStatuses_BookingStatusID] FOREIGN KEY ([BookingStatusID]) REFERENCES [BookingStatuses] ([BookingStatusID]),
    CONSTRAINT [FK_Appointments_Appointments_RescheduledFromAppointmentID] FOREIGN KEY ([RescheduledFromAppointmentID]) REFERENCES [Appointments] ([AppointmentID]),
    CONSTRAINT [CK_Appointments_1] CHECK (ConsultationPrice >= 0),
    CONSTRAINT [CK_Appointments_2] CHECK (QueueNumber IS NULL OR QueueNumber > 0),
    CONSTRAINT [CK_Appointments_3] CHECK (DurationMinutes > 0 AND DurationMinutes <= 720),
    CONSTRAINT [CK_Appointments_4] CHECK (RescheduledFromAppointmentID IS NULL OR RescheduledFromAppointmentID <> AppointmentID),
    CONSTRAINT [CK_Appointments_5] CHECK (HoldExpiresAt IS NULL OR HoldExpiresAt > CreatedAt)
);
GO

CREATE TABLE [Payments] (
    [PaymentID] INT IDENTITY(1,1) NOT NULL,
    [AppointmentID] INT NOT NULL,
    [PaymentMethodID] INT NOT NULL,
    [PaymentStatusID] INT NOT NULL,
    [Amount] DECIMAL(10,2) NOT NULL,
    [RefundedAmount] DECIMAL(10,2) NOT NULL DEFAULT (0),
    [PaidAt] DATETIME2 NULL,
    [TransactionReference] NVARCHAR(255) NULL,
    [CreatedAt] DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt] DATETIME2 NULL,
    CONSTRAINT [PK_Payments] PRIMARY KEY ([PaymentID]),
    CONSTRAINT [FK_Payments_Appointments_AppointmentID] FOREIGN KEY ([AppointmentID]) REFERENCES [Appointments] ([AppointmentID]),
    CONSTRAINT [FK_Payments_PaymentMethods_PaymentMethodID] FOREIGN KEY ([PaymentMethodID]) REFERENCES [PaymentMethods] ([PaymentMethodID]),
    CONSTRAINT [FK_Payments_PaymentStatuses_PaymentStatusID] FOREIGN KEY ([PaymentStatusID]) REFERENCES [PaymentStatuses] ([PaymentStatusID]),
    CONSTRAINT [CK_Payments_1] CHECK (Amount > 0),
    CONSTRAINT [CK_Payments_2] CHECK (RefundedAmount >= 0 AND RefundedAmount <= Amount)
);
GO

CREATE TABLE [Notifications] (
    [NotificationID] INT IDENTITY(1,1) NOT NULL,
    [UserID] INT NOT NULL,
    [Title] NVARCHAR(200) NOT NULL,
    [Body] NVARCHAR(1000) NOT NULL,
    [IsRead] BIT NOT NULL DEFAULT (0),
    [ReadAt] DATETIME2 NULL,
    [RelatedAppointmentID] INT NULL,
    [CreatedAt] DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_Notifications] PRIMARY KEY ([NotificationID]),
    CONSTRAINT [FK_Notifications_Users_UserID] FOREIGN KEY ([UserID]) REFERENCES [Users] ([UserID]),
    CONSTRAINT [FK_Notifications_Appointments_RelatedAppointmentID] FOREIGN KEY ([RelatedAppointmentID]) REFERENCES [Appointments] ([AppointmentID])
);
GO

CREATE TABLE [AppointmentStatusHistory] (
    [HistoryID] INT IDENTITY(1,1) NOT NULL,
    [AppointmentID] INT NOT NULL,
    [BookingStatusID] INT NOT NULL,
    [ChangedByUserID] INT NULL,
    [ChangedAt] DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
    [Reason] NVARCHAR(500) NULL,
    CONSTRAINT [PK_AppointmentStatusHistory] PRIMARY KEY ([HistoryID]),
    CONSTRAINT [FK_AppointmentStatusHistory_Appointments_AppointmentID] FOREIGN KEY ([AppointmentID]) REFERENCES [Appointments] ([AppointmentID]),
    CONSTRAINT [FK_AppointmentStatusHistory_BookingStatuses_BookingStatusID] FOREIGN KEY ([BookingStatusID]) REFERENCES [BookingStatuses] ([BookingStatusID]),
    CONSTRAINT [FK_AppointmentStatusHistory_Users_ChangedByUserID] FOREIGN KEY ([ChangedByUserID]) REFERENCES [Users] ([UserID])
);
GO

CREATE TABLE [Reviews] (
    [ReviewID] INT IDENTITY(1,1) NOT NULL,
    [AppointmentID] INT NOT NULL,
    [Rating] TINYINT NOT NULL,
    [Comment] NVARCHAR(1000) NULL,
    [IsVisible] BIT NOT NULL DEFAULT (1),
    [CreatedAt] DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt] DATETIME2 NULL,
    CONSTRAINT [PK_Reviews] PRIMARY KEY ([ReviewID]),
    CONSTRAINT [UQ_Reviews_AppointmentID] UNIQUE ([AppointmentID]),
    CONSTRAINT [FK_Reviews_Appointments_AppointmentID] FOREIGN KEY ([AppointmentID]) REFERENCES [Appointments] ([AppointmentID]),
    CONSTRAINT [CK_Reviews_1] CHECK (Rating BETWEEN 1 AND 5)
);
GO

/* ---- Anti-double-booking (occupying statuses: 1 Pending, 2 Confirmed,
        3 CheckedIn, 4 InConsultation; cancelled/no-show/rescheduled free the slot) ---- */
CREATE UNIQUE INDEX [UX_Appointments_Doctor_Slot]
    ON [Appointments] ([DoctorID], [AppointmentDate], [AppointmentTime])
    WHERE [BookingStatusID] IN (1, 2, 3, 4);
GO
CREATE UNIQUE INDEX [UX_Appointments_Queue]
    ON [Appointments] ([SessionID], [QueueNumber])
    WHERE [QueueNumber] IS NOT NULL AND [BookingStatusID] IN (1, 2, 3, 4);
GO
CREATE UNIQUE INDEX [UX_Appointments_RescheduledFrom]
    ON [Appointments] ([RescheduledFromAppointmentID])
    WHERE [RescheduledFromAppointmentID] IS NOT NULL;
GO
CREATE UNIQUE INDEX [UX_Patients_SelfProfile]
    ON [Patients] ([OwnerUserID])
    WHERE [RelationshipType] = N'Self' AND [OwnerUserID] IS NOT NULL;
GO
/* One successful payment per appointment (2 Paid, 6 PartiallyRefunded).
   Remove this index if partial payments are ever supported. */
CREATE UNIQUE INDEX [UX_Payments_OneSuccessful]
    ON [Payments] ([AppointmentID])
    WHERE [PaymentStatusID] IN (2, 6);
GO
CREATE UNIQUE INDEX [UX_Payments_TransactionReference]
    ON [Payments] ([TransactionReference])
    WHERE [TransactionReference] IS NOT NULL;
GO
/* ---- Helpful indexes ---- */
CREATE INDEX [IX_Appointments_Patient_Date]  ON [Appointments] ([PatientID], [AppointmentDate]);
CREATE INDEX [IX_Appointments_Clinic_Date]   ON [Appointments] ([ClinicID], [AppointmentDate], [BookingStatusID]);
CREATE INDEX [IX_DoctorSchedules_Doctor_Day] ON [DoctorSchedules] ([DoctorID], [DayOfWeek]) WHERE [IsActive] = 1;
CREATE INDEX [IX_Notifications_User_Unread]  ON [Notifications] ([UserID], [IsRead], [CreatedAt] DESC);
CREATE INDEX [IX_Payments_Appointment]       ON [Payments] ([AppointmentID]);
CREATE INDEX [IX_StatusHistory_Appointment]  ON [AppointmentStatusHistory] ([AppointmentID], [ChangedAt]);
CREATE INDEX [IX_DoctorSessions_Doctor_Date] ON [DoctorSessions] ([DoctorID], [SessionDate]) WHERE [IsActive] = 1;
CREATE INDEX [IX_Appointments_HoldExpiry]    ON [Appointments] ([HoldExpiresAt]) WHERE [BookingStatusID] = 1 AND [HoldExpiresAt] IS NOT NULL;
GO
/* ---- Seed lookups (fixed IDs: filtered indexes depend on BookingStatus IDs) ---- */
SET IDENTITY_INSERT [Genders] ON;
INSERT INTO [Genders] ([GenderID], [GenderName]) VALUES (1, N'Male'), (2, N'Female');
SET IDENTITY_INSERT [Genders] OFF;
SET IDENTITY_INSERT [Roles] ON;
INSERT INTO [Roles] ([RoleID], [RoleName]) VALUES
    (1, N'PlatformAdmin'), (2, N'Doctor'), (3, N'Patient'), (4, N'Receptionist');
SET IDENTITY_INSERT [Roles] OFF;
SET IDENTITY_INSERT [BookingStatuses] ON;
INSERT INTO [BookingStatuses] ([BookingStatusID], [StatusName], [SortOrder]) VALUES
    (1, N'Pending', 1), (2, N'Confirmed', 2), (3, N'CheckedIn', 3), (4, N'InConsultation', 4),
    (5, N'Completed', 5), (6, N'Cancelled', 6), (7, N'NoShow', 7), (8, N'Rescheduled', 8);
SET IDENTITY_INSERT [BookingStatuses] OFF;
SET IDENTITY_INSERT [PaymentStatuses] ON;
INSERT INTO [PaymentStatuses] ([PaymentStatusID], [StatusName]) VALUES
    (1, N'Pending'), (2, N'Paid'), (3, N'Failed'), (4, N'Cancelled'),
    (5, N'Refunded'), (6, N'PartiallyRefunded');
SET IDENTITY_INSERT [PaymentStatuses] OFF;
SET IDENTITY_INSERT [PaymentMethods] ON;
INSERT INTO [PaymentMethods] ([PaymentMethodID], [MethodName]) VALUES
    (1, N'Cash'), (2, N'Card'), (3, N'Online');
SET IDENTITY_INSERT [PaymentMethods] OFF;
INSERT INTO [Specializations] ([Name]) VALUES
    (N'Cardiology'), (N'Dermatology'), (N'Dentistry'),
    (N'Neurology'), (N'Pediatrics'), (N'Ophthalmology');
GO
/* ============================================================
   Booking guard: overlap + capacity, transactionally.
   The filtered unique index stops identical start times; this
   procedure stops OVERLAPPING appointments (10:00-10:30 vs
   10:15-10:45) for the doctor and for the patient, enforces
   session and daily capacity, snapshots price/duration, and
   assigns the next queue number inside the session.
   Locking the Doctors and Patients rows serializes concurrent
   bookings for the same doctor / patient.
   ============================================================ */
CREATE OR ALTER PROCEDURE [usp_BookAppointment]
    @DoctorID INT, @ClinicID INT, @SessionID INT, @PatientID INT,
    @BookedByUserID INT, @AppointmentDate DATE, @AppointmentTime TIME,
    @DurationMinutes INT = NULL,          -- NULL = DoctorClinics default
    @ConsultationPrice DECIMAL(10,2) = NULL, -- NULL = DoctorClinics price
    @BookingStatusID INT = 1,             -- 1 Pending (online) / 2 Confirmed (cash, reception)
    @HoldMinutes INT = 10,                -- pending hold; ignored when confirmed
    @RescheduledFromAppointmentID INT = NULL,
    @VisitReason NVARCHAR(500) = NULL,
    @Notes NVARCHAR(MAX) = NULL,
    @AppointmentID INT OUTPUT,
    @QueueNumber INT OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRY
        BEGIN TRANSACTION;

        /* Serialize bookings for this doctor and this patient */
        DECLARE @Lock INT;
        SELECT @Lock = [DoctorID] FROM [Doctors] WITH (UPDLOCK, HOLDLOCK) WHERE [DoctorID] = @DoctorID;
        SELECT @Lock = [PatientID] FROM [Patients] WITH (UPDLOCK, HOLDLOCK) WHERE [PatientID] = @PatientID;

        DECLARE @Price DECIMAL(10,2), @DefaultDuration INT, @MaxPerDay INT;
        SELECT @Price = [ConsultationPrice], @DefaultDuration = [ConsultationDurationMinutes],
               @MaxPerDay = [MaxPatientsPerDay]
        FROM [DoctorClinics]
        WHERE [DoctorID] = @DoctorID AND [ClinicID] = @ClinicID AND [IsActive] = 1;
        IF @Price IS NULL THROW 50001, 'Doctor is not actively assigned to this clinic.', 1;

        DECLARE @SessionStart TIME, @SessionEnd TIME, @SessionMax INT;
        SELECT @SessionStart = [StartTime], @SessionEnd = [EndTime], @SessionMax = [MaxPatients]
        FROM [DoctorSessions]
        WHERE [SessionID] = @SessionID AND [DoctorID] = @DoctorID
          AND [ClinicID] = @ClinicID AND [SessionDate] = @AppointmentDate AND [IsActive] = 1;
        IF @SessionStart IS NULL THROW 50002, 'Session does not match doctor/clinic/date or is inactive.', 1;

        SET @DurationMinutes = ISNULL(@DurationMinutes, @DefaultDuration);
        SET @ConsultationPrice = ISNULL(@ConsultationPrice, @Price);
        DECLARE @StartMin INT = DATEDIFF(MINUTE, CAST('00:00' AS TIME), @AppointmentTime);
        DECLARE @EndMin INT = @StartMin + @DurationMinutes;
        IF @AppointmentTime < @SessionStart
           OR @EndMin > DATEDIFF(MINUTE, CAST('00:00' AS TIME), @SessionEnd)
            THROW 50003, 'Appointment falls outside the session.', 1;

        /* Doctor overlap (occupying statuses 1-4) */
        IF EXISTS (
            SELECT 1 FROM [Appointments]
            WHERE [DoctorID] = @DoctorID AND [AppointmentDate] = @AppointmentDate
              AND [BookingStatusID] IN (1,2,3,4)
              AND DATEDIFF(MINUTE, CAST('00:00' AS TIME), [AppointmentTime]) < @EndMin
              AND DATEDIFF(MINUTE, CAST('00:00' AS TIME), [AppointmentTime]) + [DurationMinutes] > @StartMin)
            THROW 50004, 'Doctor already has an overlapping appointment.', 1;

        /* Patient overlap with any doctor */
        IF EXISTS (
            SELECT 1 FROM [Appointments]
            WHERE [PatientID] = @PatientID AND [AppointmentDate] = @AppointmentDate
              AND [BookingStatusID] IN (1,2,3,4)
              AND DATEDIFF(MINUTE, CAST('00:00' AS TIME), [AppointmentTime]) < @EndMin
              AND DATEDIFF(MINUTE, CAST('00:00' AS TIME), [AppointmentTime]) + [DurationMinutes] > @StartMin)
            THROW 50005, 'Patient already has an overlapping appointment.', 1;

        /* Capacity: session, then doctor-clinic daily cap */
        IF @SessionMax IS NOT NULL AND
           (SELECT COUNT(*) FROM [Appointments]
            WHERE [SessionID] = @SessionID AND [BookingStatusID] IN (1,2,3,4)) >= @SessionMax
            THROW 50006, 'Session is full.', 1;
        IF @MaxPerDay IS NOT NULL AND
           (SELECT COUNT(*) FROM [Appointments]
            WHERE [DoctorID] = @DoctorID AND [ClinicID] = @ClinicID
              AND [AppointmentDate] = @AppointmentDate AND [BookingStatusID] IN (1,2,3,4)) >= @MaxPerDay
            THROW 50007, 'Daily capacity reached for this doctor at this clinic.', 1;

        SELECT @QueueNumber = ISNULL(MAX([QueueNumber]), 0) + 1
        FROM [Appointments] WHERE [SessionID] = @SessionID;

        INSERT INTO [Appointments]
            ([DoctorID],[ClinicID],[PatientID],[BookedByUserID],[BookingStatusID],
             [AppointmentDate],[AppointmentTime],[DurationMinutes],[ConsultationPrice],
             [QueueNumber],[SessionID],[RescheduledFromAppointmentID],[HoldExpiresAt],
             [VisitReason],[Notes])
        VALUES
            (@DoctorID,@ClinicID,@PatientID,@BookedByUserID,@BookingStatusID,
             @AppointmentDate,@AppointmentTime,@DurationMinutes,@ConsultationPrice,
             @QueueNumber,@SessionID,@RescheduledFromAppointmentID,
             CASE WHEN @BookingStatusID = 1
                  THEN DATEADD(MINUTE, @HoldMinutes, SYSUTCDATETIME()) END,
             @VisitReason,@Notes);
        SET @AppointmentID = CAST(SCOPE_IDENTITY() AS INT);

        INSERT INTO [AppointmentStatusHistory] ([AppointmentID],[BookingStatusID],[ChangedByUserID],[Reason])
        VALUES (@AppointmentID, @BookingStatusID, @BookedByUserID, N'Created');

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END;
GO
/* Expire pending holds (run from a background job every minute).
   Cancelling releases the slot in the filtered unique indexes. */
CREATE OR ALTER PROCEDURE [usp_ExpirePendingHolds]
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRANSACTION;
    DECLARE @Expired TABLE ([AppointmentID] INT);
    UPDATE [Appointments] SET [BookingStatusID] = 6, [UpdatedAt] = SYSUTCDATETIME()
    OUTPUT inserted.[AppointmentID] INTO @Expired
    WHERE [BookingStatusID] = 1 AND [HoldExpiresAt] IS NOT NULL
      AND [HoldExpiresAt] < SYSUTCDATETIME();
    INSERT INTO [AppointmentStatusHistory] ([AppointmentID],[BookingStatusID],[Reason])
    SELECT [AppointmentID], 6, N'Pending hold expired' FROM @Expired;
    COMMIT TRANSACTION;
    SELECT COUNT(*) AS [ExpiredCount] FROM @Expired;
END;
GO
/* Remaining application-layer rules:
   - Validate weekly schedule overlaps for a doctor across ALL clinics when
     creating DoctorSchedules (time-range overlap cannot be a unique index).
   - Generate DoctorSessions from DoctorSchedules minus DoctorScheduleExceptions.
   - Only allow Reviews for Completed appointments; verify family-member
     authorization before exposing another adult's data.
   - Rescheduling: create the replacement (RescheduledFromAppointmentID),
     mark the original Rescheduled, refund/credit its payment explicitly.
   - PasswordHash: Argon2id / bcrypt / ASP.NET Core Identity hasher. */
