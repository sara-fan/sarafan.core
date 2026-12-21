// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.
// This file is a part of the Sarafan application

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sarafan.Core.Data.Migrations;

/// <inheritdoc />
public partial class _20261221185134_0_5_2_Remove_Cost_Limit : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "ck_order_product_audit_source",
            table: "order_product_audit_events");

        migrationBuilder.AddCheckConstraint(
            name: "ck_order_product_audit_source",
            table: "order_product_audit_events",
            sql: "(kind = 200 AND actor_id IS NOT NULL AND before IS NOT NULL) OR (kind IN (0, 100) AND actor_id IS NULL)");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "ck_order_product_audit_source",
            table: "order_product_audit_events");

        // Preserve corrections recorded without rates while enforcing the previous rule on new writes.
        migrationBuilder.Sql("""
            ALTER TABLE order_product_audit_events
            ADD CONSTRAINT ck_order_product_audit_source
            CHECK ((kind = 200 AND actor_id IS NOT NULL AND before IS NOT NULL AND usd_rate_id IS NOT NULL)
                OR (kind IN (0, 100) AND actor_id IS NULL)) NOT VALID;
            """);
    }
}
