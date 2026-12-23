using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EhGezly.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class Round5APaymentArchitecture : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Payments_AppointmentID",
                table: "Payments");

            migrationBuilder.AddColumn<string>(
                name: "Purpose",
                table: "Payments",
                type: "TEXT",
                nullable: false,
                defaultValue: "FullPayment");

            migrationBuilder.CreateTable(
                name: "ClinicPaymentPolicies",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ClinicID = table.Column<int>(type: "INTEGER", nullable: false),
                    CollectionModel = table.Column<string>(type: "TEXT", nullable: false),
                    DepositCalculationType = table.Column<string>(type: "TEXT", nullable: false),
                    FixedDepositMinor = table.Column<long>(type: "INTEGER", nullable: false),
                    DepositPercentageBasisPoints = table.Column<int>(type: "INTEGER", nullable: true),
                    Currency = table.Column<string>(type: "TEXT", nullable: false),
                    CashBookingEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    OnlineBookingEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    Version = table.Column<int>(type: "INTEGER", nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClinicPaymentPolicies", x => x.Id);
                    table.CheckConstraint("CK_ClinicPaymentPolicies_Amounts", "\"FixedDepositMinor\" >= 0 AND \"Version\" > 0 AND \"Currency\" = 'EGP'");
                    table.ForeignKey(
                        name: "FK_ClinicPaymentPolicies_Clinics_ClinicID",
                        column: x => x.ClinicID,
                        principalTable: "Clinics",
                        principalColumn: "ClinicID",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PaymentAttempts",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AppointmentID = table.Column<int>(type: "INTEGER", nullable: false),
                    PaymentID = table.Column<int>(type: "INTEGER", nullable: true),
                    Purpose = table.Column<string>(type: "TEXT", nullable: false),
                    Provider = table.Column<string>(type: "TEXT", nullable: false),
                    ProviderOrderReference = table.Column<string>(type: "TEXT", nullable: true),
                    ProviderTransactionReference = table.Column<string>(type: "TEXT", nullable: true),
                    MerchantReference = table.Column<string>(type: "TEXT", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "TEXT", nullable: false),
                    AmountMinor = table.Column<long>(type: "INTEGER", nullable: false),
                    Currency = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    ReconciliationStatus = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CompletedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    FailureCode = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentAttempts", x => x.Id);
                    table.CheckConstraint("CK_PaymentAttempts_Amount", "\"AmountMinor\" > 0 AND \"Currency\" = 'EGP'");
                    table.ForeignKey(
                        name: "FK_PaymentAttempts_Appointments_AppointmentID",
                        column: x => x.AppointmentID,
                        principalTable: "Appointments",
                        principalColumn: "AppointmentID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PaymentAttempts_Payments_PaymentID",
                        column: x => x.PaymentID,
                        principalTable: "Payments",
                        principalColumn: "PaymentID",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PaymentRefundRequests",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    PaymentID = table.Column<int>(type: "INTEGER", nullable: false),
                    RefundID = table.Column<int>(type: "INTEGER", nullable: true),
                    Provider = table.Column<string>(type: "TEXT", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "TEXT", nullable: false),
                    AmountMinor = table.Column<long>(type: "INTEGER", nullable: false),
                    Currency = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    ProviderRefundReference = table.Column<string>(type: "TEXT", nullable: true),
                    FailureCode = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CompletedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentRefundRequests", x => x.Id);
                    table.CheckConstraint("CK_PaymentRefundRequests_Amount", "\"AmountMinor\" > 0 AND \"Currency\" = 'EGP'");
                    table.ForeignKey(
                        name: "FK_PaymentRefundRequests_PaymentRefunds_RefundID",
                        column: x => x.RefundID,
                        principalTable: "PaymentRefunds",
                        principalColumn: "RefundID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PaymentRefundRequests_Payments_PaymentID",
                        column: x => x.PaymentID,
                        principalTable: "Payments",
                        principalColumn: "PaymentID",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "AppointmentFinancialTerms",
                columns: table => new
                {
                    AppointmentID = table.Column<int>(type: "INTEGER", nullable: false),
                    ConsultationAmountMinor = table.Column<long>(type: "INTEGER", nullable: false),
                    RequiredOnlineAmountMinor = table.Column<long>(type: "INTEGER", nullable: false),
                    OnlineBooking = table.Column<bool>(type: "INTEGER", nullable: false),
                    Currency = table.Column<string>(type: "TEXT", nullable: false),
                    CollectionModel = table.Column<string>(type: "TEXT", nullable: false),
                    DepositCalculationType = table.Column<string>(type: "TEXT", nullable: false),
                    PaymentPolicyId = table.Column<long>(type: "INTEGER", nullable: true),
                    PaymentPolicyVersion = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AppointmentFinancialTerms", x => x.AppointmentID);
                    table.CheckConstraint("CK_AppointmentFinancialTerms_Amounts", "\"ConsultationAmountMinor\" > 0 AND \"RequiredOnlineAmountMinor\" >= 0 AND \"RequiredOnlineAmountMinor\" <= \"ConsultationAmountMinor\" AND \"Currency\" = 'EGP'");
                    table.ForeignKey(
                        name: "FK_AppointmentFinancialTerms_Appointments_AppointmentID",
                        column: x => x.AppointmentID,
                        principalTable: "Appointments",
                        principalColumn: "AppointmentID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AppointmentFinancialTerms_ClinicPaymentPolicies_PaymentPolicyId",
                        column: x => x.PaymentPolicyId,
                        principalTable: "ClinicPaymentPolicies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PaymentProviderEvents",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Provider = table.Column<string>(type: "TEXT", nullable: false),
                    ProviderEventReference = table.Column<string>(type: "TEXT", nullable: false),
                    ProviderTransactionReference = table.Column<string>(type: "TEXT", nullable: false),
                    MerchantReference = table.Column<string>(type: "TEXT", nullable: false),
                    ProviderOrderReference = table.Column<string>(type: "TEXT", nullable: false),
                    PaymentAttemptId = table.Column<long>(type: "INTEGER", nullable: true),
                    AmountMinor = table.Column<long>(type: "INTEGER", nullable: false),
                    Currency = table.Column<string>(type: "TEXT", nullable: false),
                    EventType = table.Column<string>(type: "TEXT", nullable: false),
                    ProcessingStatus = table.Column<string>(type: "TEXT", nullable: false),
                    ReceivedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ProcessedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    FailureCode = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentProviderEvents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PaymentProviderEvents_PaymentAttempts_PaymentAttemptId",
                        column: x => x.PaymentAttemptId,
                        principalTable: "PaymentAttempts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Payments_AppointmentID_Purpose",
                table: "Payments",
                columns: new[] { "AppointmentID", "Purpose" },
                unique: true,
                filter: "\"PaymentStatusID\" IN (2, 6)");

            migrationBuilder.CreateIndex(
                name: "IX_AppointmentFinancialTerms_PaymentPolicyId",
                table: "AppointmentFinancialTerms",
                column: "PaymentPolicyId");

            migrationBuilder.CreateIndex(
                name: "IX_ClinicPaymentPolicies_ClinicID",
                table: "ClinicPaymentPolicies",
                column: "ClinicID",
                unique: true,
                filter: "\"IsActive\" = 1");

            migrationBuilder.CreateIndex(
                name: "IX_ClinicPaymentPolicies_ClinicID_Version",
                table: "ClinicPaymentPolicies",
                columns: new[] { "ClinicID", "Version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentAttempts_AppointmentID_Purpose",
                table: "PaymentAttempts",
                columns: new[] { "AppointmentID", "Purpose" },
                unique: true,
                filter: "\"Status\" IN ('Created','Pending','RequiresReconciliation')");

            migrationBuilder.CreateIndex(
                name: "IX_PaymentAttempts_IdempotencyKey",
                table: "PaymentAttempts",
                column: "IdempotencyKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentAttempts_MerchantReference",
                table: "PaymentAttempts",
                column: "MerchantReference",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentAttempts_PaymentID",
                table: "PaymentAttempts",
                column: "PaymentID");

            migrationBuilder.CreateIndex(
                name: "IX_PaymentAttempts_Provider_ProviderOrderReference",
                table: "PaymentAttempts",
                columns: new[] { "Provider", "ProviderOrderReference" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentAttempts_Provider_ProviderTransactionReference",
                table: "PaymentAttempts",
                columns: new[] { "Provider", "ProviderTransactionReference" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentProviderEvents_PaymentAttemptId",
                table: "PaymentProviderEvents",
                column: "PaymentAttemptId");

            migrationBuilder.CreateIndex(
                name: "IX_PaymentProviderEvents_Provider_ProviderEventReference",
                table: "PaymentProviderEvents",
                columns: new[] { "Provider", "ProviderEventReference" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentRefundRequests_IdempotencyKey",
                table: "PaymentRefundRequests",
                column: "IdempotencyKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentRefundRequests_PaymentID",
                table: "PaymentRefundRequests",
                column: "PaymentID");

            migrationBuilder.CreateIndex(
                name: "IX_PaymentRefundRequests_Provider_ProviderRefundReference",
                table: "PaymentRefundRequests",
                columns: new[] { "Provider", "ProviderRefundReference" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentRefundRequests_RefundID",
                table: "PaymentRefundRequests",
                column: "RefundID");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AppointmentFinancialTerms");

            migrationBuilder.DropTable(
                name: "PaymentProviderEvents");

            migrationBuilder.DropTable(
                name: "PaymentRefundRequests");

            migrationBuilder.DropTable(
                name: "ClinicPaymentPolicies");

            migrationBuilder.DropTable(
                name: "PaymentAttempts");

            migrationBuilder.DropIndex(
                name: "IX_Payments_AppointmentID_Purpose",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "Purpose",
                table: "Payments");

            migrationBuilder.CreateIndex(
                name: "IX_Payments_AppointmentID",
                table: "Payments",
                column: "AppointmentID",
                unique: true,
                filter: "\"PaymentStatusID\" IN (2, 6)");
        }
    }
}
