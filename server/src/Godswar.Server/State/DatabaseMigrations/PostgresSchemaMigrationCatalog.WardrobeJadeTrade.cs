namespace Godswar.Server.State;

internal static partial class PostgresSchemaMigrationCatalog
{
    /// <summary>
    /// WARDROBE-JADES (the admin bt2 o1): the Pet Manager's Magic Jade -> Wardrobe Jade trade is audited in
    /// pet_operation_audit as <c>trade_wardrobe_jade</c>. The constraint is rebuilt as v10 = the v9 set (migration
    /// 167, the live definition on 28 Nov 2026) plus the new verb, the same NOT VALID / VALIDATE / rename order.
    /// </summary>
    private static PostgresSchemaMigration
        CreateWardrobeJadeTradeAuditOperation() => new(
            "20261128_259_pet_wardrobe_jade_trade_audit",
            "Record a Pet Manager Wardrobe Jade trade in the authoritative pet audit",
            """
            ALTER TABLE public.pet_operation_audit
                ADD CONSTRAINT ck_pet_operation_audit_operation_v10
                CHECK (
                    operation IN (
                        'owner_merge',
                        'pet_merge',
                        'rebirth',
                        'soul_contract',
                        'take',
                        'summon',
                        'dismiss',
                        'reveal_growth',
                        'reset_basic_savvy',
                        'change_appearance',
                        'bind',
                        'seal',
                        'unseal',
                        'hatch',
                        'level_up',
                        'check_growth',
                        'claim_pet_call',
                        'claim_merge',
                        'change_gender',
                        'delete',
                        'trade_wardrobe_jade'
                    )
                )
                NOT VALID;

            ALTER TABLE public.pet_operation_audit
                VALIDATE CONSTRAINT
                    ck_pet_operation_audit_operation_v10;

            ALTER TABLE public.pet_operation_audit
                DROP CONSTRAINT
                    pet_operation_audit_operation_check;

            ALTER TABLE public.pet_operation_audit
                RENAME CONSTRAINT
                    ck_pet_operation_audit_operation_v10
                TO pet_operation_audit_operation_check;
            """);
}
