namespace BcDevEnv.TestRunner;

using Microsoft.DemoTool;
using Microsoft.DemoData.Warehousing;

codeunit 50115 "BcDevEnv Demo Data Setup"
{
    Access = Internal;

    [EventSubscriber(ObjectType::Codeunit, Codeunit::"BcDevEnv Test Runner", OnInitializeDemoData, '', false, false)]
    local procedure InitializeDemoData(TestTypeValue: Integer; var Handled: Boolean)
    var
        ContosoDemoTool: Codeunit "Contoso Demo Tool";
        WarehouseModule: Codeunit "Warehouse Module";
    begin
        if TestTypeValue = 2 then
            ContosoDemoTool.CreateSetupDemoData()
        else begin
            ContosoDemoTool.CreateAllDemoData();
            WarehouseModule.DeleteWarehouseEmployee();
        end;
        Handled := true;
    end;
}
