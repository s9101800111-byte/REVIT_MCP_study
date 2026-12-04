import { Tool } from "@modelcontextprotocol/sdk/types.js";

/**
 * execute_csharp — compile AI-written C# inside the Revit process (Roslyn, in memory, no DLL file)
 * and run it once. C# side: MCP/Core/Commands/CommandExecutor.ExecuteCSharp.cs. Revit 2025+ only.
 */
export const scriptTools: Tool[] = [
    {
        name: "execute_csharp",
        description:
            "在 Revit 內即時編譯並執行一段 C# 程式碼（Roslyn 在記憶體中編譯，不產生 DLL 檔，執行完即卸載）。只支援 Revit 2025 以上。" +
            "【使用優先順序，必須遵守】先查固定工具，查不到才用 execute_csharp：呼叫本工具前，先檢查現有的 revit-mcp 固定工具（單支或幾支組合）能否完成需求，能就用固定工具；" +
            "只有固定工具都做不到、或逐筆呼叫次數多到不實際（例如要對上百個元件逐一查詢）時才用本工具。" +
            "判定「固定工具做不到」之前，必須先實際查證：需要元件的參數值（長度、面積、樓層、類型等）時，先用 get_category_fields 查該類別有哪些欄位，再看 query_elements_with_filter 能否帶回這些欄位；查過確認拿不到才算做不到，不能只憑印象判斷。元件的歸屬（在哪個樓層、哪個房間、依附哪個主體）也算參數值，同樣要先查欄位，不能因為一次查詢結果沒帶回就斷定拿不到。" +
            "例外只有一種：使用者明確點名要寫 C# 或要用 execute_csharp（例如「直接寫 C#」「用 execute_csharp」）。「用程式算」「幫我算一下」這類說法不算點名，仍要先查固定工具。" +
            "寫法一（建議）：只寫方法本體，可用變數 uiapp（UIApplication）、doc（作用中 Document）、args（JObject，對應參數 args），用 return 回傳結果；" +
            "已自動 using System、System.Linq、System.Collections.Generic、Autodesk.Revit.DB、Autodesk.Revit.DB.Architecture、Autodesk.Revit.UI、Newtonsoft.Json.Linq。" +
            "寫法二：完整類別 public static class AiScript { public static object Run(UIApplication uiapp, Document doc, JObject args) { ... } }，需要其他 using 時用這種。" +
            "回傳值請用數字、字串、清單或匿名物件（Revit 元件只會回傳 Id／名稱／類別）。" +
            "撰寫前：不確定的類別、方法簽章、enum 先查本機 RevitAPI.xml（Revit 安裝資料夾）或 https://www.revitapidocs.com/2026/，不要憑記憶猜 API；除錯不要用 TaskDialog，改用 return 回傳變數值或中間結果。" +
            "寫入模型仍須自己用 using (var t = new Transaction(doc, \"...\")) { t.Start(); ... t.Commit(); }。" +
            "整段執行包在 TransactionGroup「AI Script」內：dryRun=false（預設）保留變更，整批在 Revit 復原清單只佔一步，Ctrl+Z 一次全部還原；" +
            "dryRun=true 執行後列出變更清單並整批還原，模型不變。執行中丟例外會整批還原。" +
            "回傳 Result、Changes（新增／修改／刪除的元件數與前 50 筆）、Warnings、CompileMs、RunMs。編譯錯誤會附行號與錯誤代碼，請依此修正後重送。" +
            "安全規則（呼叫者必須遵守）：程式含刪除元件、或預期一次修改大量元件時，先用 dryRun=true 把變更清單給使用者確認，使用者同意後才用 dryRun=false 執行。" +
            "禁止：網路、登錄檔、啟動外部程式、寫入／刪除／搬移檔案（讀檔可以）、TaskDialog／MessageBox／ShowDialog 等強制回應視窗與 Selection.Pick* 互動點選（會卡住回應；要用選取請先選好再讀 uidoc.Selection.GetElementIds()）、while(true) / for(;;) 這類沒有上限的迴圈（Revit 主執行緒無法中止，只能強制關閉 Revit）。" +
            "觸發條件（皆以固定工具做不到為前提）：現有工具做不到的查詢或修改、一次性批次處理、使用者點名要寫 C# 或用 execute_csharp、開發新工具前的快速試作。",
        inputSchema: {
            type: "object",
            properties: {
                code: { type: "string", description: "C# 程式碼：方法本體（建議）或完整的 AiScript 類別" },
                args: { type: "object", description: "傳給程式的參數，在程式裡用 args[\"key\"] 讀取（選填）" },
                dryRun: { type: "boolean", description: "true = 執行後列出變更並整批還原，模型不變；false（預設）= 保留變更，Ctrl+Z 一次還原", default: false },
                name: { type: "string", description: "這次執行的簡短名稱，會顯示在 Revit 復原清單「AI Script: 名稱」（選填）" }
            },
            required: ["code"]
        }
    }
];
