using System.Text.Json.Nodes;
using DesktopPilot.Core.Safety;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class SafetyPolicyTests
{
    [Fact]
    public void Blocks_Disallowed_Tools()
    {
        var policy = new SafetyPolicy();
        foreach (var tool in new[] { "notifications", "clipboard", "logs", "screenshot" })
        {
            var res = policy.ValidateToolCall(tool, new JsonObject());
            Assert.False(res.Allowed);
        }
        foreach (var tool in new[] { "windows", "window", "look", "act", "launch", "memory_read", "memory_save", "key_burst", "repeat_until", "screen_write", "screen_clear", "pilot_cursor" })
        {
            Assert.Contains(tool, policy.AllowedTools);
        }
    }

    [Fact]
    public void PilotMcpToolTitle_Uses_SingleSourceOfTruth_And_Rejects_Blocked_Or_NonPilot()
    {
        var expected13 = new[]
        {
            "windows", "window", "look", "act", "launch",
            "memory_read", "memory_save", "key_burst", "repeat_until",
            "screen_write", "screen_clear", "pilot_cursor", "speak"
        };

        Assert.Equal(expected13.Length, SafetyPolicy.DefaultAllowedToolNames.Count);
        foreach (var tool in expected13)
        {
            Assert.Contains(tool, SafetyPolicy.DefaultAllowedToolNames);
            Assert.True(SafetyPolicy.IsPilotMcpToolTitle($"{SafetyPolicy.McpToolTitlePrefix}{tool}"));
        }

        foreach (var blocked in new[] { "notifications", "clipboard", "logs", "screenshot", "run_command", "write_file" })
        {
            Assert.DoesNotContain(blocked, SafetyPolicy.DefaultAllowedToolNames);
            Assert.False(SafetyPolicy.IsPilotMcpToolTitle($"{SafetyPolicy.McpToolTitlePrefix}{blocked}"));
        }

        Assert.False(SafetyPolicy.IsPilotMcpToolTitle(null));
        Assert.False(SafetyPolicy.IsPilotMcpToolTitle(""));
        Assert.False(SafetyPolicy.IsPilotMcpToolTitle("windows"));
        Assert.False(SafetyPolicy.IsPilotMcpToolTitle("run_command"));
    }

    [Fact]
    public void Blocks_Image_Modes_And_Foreground_By_Default()
    {
        var policy = new SafetyPolicy();
        Assert.False(policy.ValidateToolCall("look", new JsonObject { ["show"] = "image" }).Allowed);
        Assert.False(policy.ValidateToolCall("look", new JsonObject { ["show"] = "both" }).Allowed);
        Assert.False(policy.ValidateToolCall("look", new JsonObject { ["foreground"] = true }).Allowed);
        Assert.True(policy.ValidateToolCall("look", new JsonObject { ["show"] = "elements", ["max_elements"] = 15 }).Allowed);
    }

    [Fact]
    public void Blocks_Coordinate_Only_Steps()
    {
        var policy = new SafetyPolicy();
        var args = new JsonObject
        {
            ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["x"] = 100, ["y"] = 200 })
        };
        Assert.False(policy.ValidateToolCall("act", args).Allowed);
    }

    [Fact]
    public void Flags_Irreversible_Steps_For_Confirmation()
    {
        var policy = new SafetyPolicy();
        var args = new JsonObject
        {
            ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = "Send Email" })
        };
        var res = policy.ValidateToolCall("act", args);
        Assert.True(res.Allowed);
        Assert.True(res.RequiresConfirmation);
    }

    [Theory]
    [InlineData("Display Settings")]
    [InlineData("System Information")]
    [InlineData("Sender Name")]
    [InlineData("Payload Preview")]
    [InlineData("عرض الإعدادات")]
    [InlineData("معلومات النظام")]
    [InlineData("حول التطبيق")]
    public void Does_Not_FalsePositive_On_Benign_Substrings_In_Targets(string target)
    {
        var policy = new SafetyPolicy();
        var args = new JsonObject
        {
            ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = target })
        };
        var res = policy.ValidateToolCall("act", args);
        Assert.True(res.Allowed);
        Assert.False(res.RequiresConfirmation);
    }

    [Fact]
    public void Pure_TypeText_Prose_Does_Not_FalsePositive_Unless_Submitted_In_Same_Batch()
    {
        var policy = new SafetyPolicy();

        // Pure text entry without submit key/click -> no false positive
        var pureType = new JsonObject
        {
            ["steps"] = new JsonArray(new JsonObject
            {
                ["kind"] = "typeText",
                ["target"] = "[37]",
                ["text"] = "Please send me the display information and buy notes — ارسلها لاحقا"
            })
        };
        var pureRes = policy.ValidateToolCall("act", pureType);
        Assert.True(pureRes.Allowed);
        Assert.False(pureRes.RequiresConfirmation);

        // Paired with submit: true -> requires confirmation
        var withSubmitFlag = new JsonObject
        {
            ["steps"] = new JsonArray(new JsonObject
            {
                ["kind"] = "typeText",
                ["target"] = "[37]",
                ["text"] = "Please delete this account",
                ["submit"] = true
            })
        };
        Assert.True(policy.ValidateToolCall("act", withSubmitFlag).RequiresConfirmation);

        // Paired with key: enter in same act batch -> requires confirmation
        var withEnter = new JsonObject
        {
            ["steps"] = new JsonArray(
                new JsonObject { ["kind"] = "typeText", ["target"] = "[37]", ["text"] = "delete all" },
                new JsonObject { ["kind"] = "key", ["key"] = "enter" })
        };
        Assert.True(policy.ValidateToolCall("act", withEnter).RequiresConfirmation);

        // Paired with following click in same act batch -> fail-safe requires confirmation
        var withClick = new JsonObject
        {
            ["steps"] = new JsonArray(
                new JsonObject { ["kind"] = "typeText", ["target"] = "[37]", ["text"] = "how to delete a folder" },
                new JsonObject { ["kind"] = "click", ["target"] = "[40]" })
        };
        Assert.True(policy.ValidateToolCall("act", withClick).RequiresConfirmation);
    }

    [Theory]
    [InlineData("ctrl+return")]
    [InlineData("control+enter")]
    [InlineData("ctrl + enter")]
    [InlineData("Control + Return")]
    [InlineData("alt + s")]
    [InlineData("tab enter")]
    public void Submit_Key_Aliases_And_Whitespace_Require_Confirmation_In_Same_Batch(string submitKey)
    {
        var policy = new SafetyPolicy();
        var args = new JsonObject
        {
            ["steps"] = new JsonArray(
                new JsonObject { ["kind"] = "typeText", ["target"] = "[37]", ["text"] = "delete everything" },
                new JsonObject { ["kind"] = "key", ["key"] = submitKey })
        };
        var res = policy.ValidateToolCall("act", args);
        Assert.True(res.Allowed);
        Assert.True(res.RequiresConfirmation);
    }

    [Theory]
    [InlineData("Send Email")]
    [InlineData("Pay $50")]
    [InlineData("Delete Account")]
    [InlineData("Format Drive")]
    [InlineData("Confirm Order")]
    [InlineData("ارسل الرسالة")]
    [InlineData("أرسل")]
    [InlineData("إرسال")]
    [InlineData("ارسلها")]
    [InlineData("احذفه")]
    [InlineData("حذف الحساب")]
    [InlineData("الحذف")]
    [InlineData("تأكيدها")]
    [InlineData("تأكيد الطلب")]
    [InlineData("دفع الفاتورة")]
    [InlineData("إزالة")]
    public void TruePositive_English_And_Arabic_Including_AttachedForms_Require_Confirmation(string target)
    {
        var policy = new SafetyPolicy();
        var args = new JsonObject
        {
            ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = target })
        };
        var res = policy.ValidateToolCall("act", args);
        Assert.True(res.Allowed);
        Assert.True(res.RequiresConfirmation);
    }

    [Fact]
    public void Delete_Key_Step_Still_Requires_Confirmation()
    {
        var policy = new SafetyPolicy();
        var args = new JsonObject
        {
            ["steps"] = new JsonArray(new JsonObject { ["kind"] = "key", ["key"] = "delete" })
        };
        var res = policy.ValidateToolCall("act", args);
        Assert.True(res.Allowed);
        Assert.True(res.RequiresConfirmation);
    }

    [Theory]
    [InlineData("delete_account")]
    [InlineData("DeleteButton")]
    [InlineData("btn-send-email")]
    [InlineData("HTMLDeleteBtn")]
    [InlineData("confirm_order_btn")]
    [InlineData("Checkout")]
    [InlineData("CheckOut")]
    [InlineData("CheckOutButton")]
    public void ActionBearing_Identifiers_Split_On_Snake_Kebab_And_CamelCase_Require_Confirmation(string identifier)
    {
        var policy = new SafetyPolicy();
        var byTarget = new JsonObject
        {
            ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = identifier })
        };
        Assert.True(policy.ValidateToolCall("act", byTarget).RequiresConfirmation);

        var bySelector = new JsonObject
        {
            ["steps"] = new JsonArray(new JsonObject
            {
                ["kind"] = "click",
                ["selector"] = new JsonObject { ["automationId"] = identifier }
            })
        };
        Assert.True(policy.ValidateToolCall("act", bySelector).RequiresConfirmation);
    }

    [Fact]
    public void Benign_Prose_Containing_Identifier_Keywords_In_Pure_TypeText_Does_Not_FalsePositive()
    {
        var policy = new SafetyPolicy();
        var proseArgs = new JsonObject
        {
            ["steps"] = new JsonArray(new JsonObject
            {
                ["kind"] = "typeText",
                ["target"] = "[37]",
                ["text"] = "Document delete_account and DeleteButton in the guide"
            })
        };
        var res = policy.ValidateToolCall("act", proseArgs);
        Assert.True(res.Allowed);
        Assert.False(res.RequiresConfirmation);

        var benignIdentifiers = new[] { "DisplaySettingsBtn", "system_information_panel", "sender-name-input" };
        foreach (var id in benignIdentifiers)
        {
            var clickRes = policy.ValidateToolCall("act", new JsonObject
            {
                ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = id })
            });
            Assert.True(clickRes.Allowed);
            Assert.False(clickRes.RequiresConfirmation);
        }
    }

    [Fact]
    public void Launch_Allows_Safe_Apps_Blocks_Shells_And_Confirms_Unknown()
    {
        var policy = new SafetyPolicy();
        Assert.True(policy.ValidateToolCall("launch", new JsonObject
        {
            ["app"] = "brave",
            ["args"] = "https://www.google.com/search?q=weather+today"
        }).Allowed);

        Assert.True(policy.ValidateToolCall("launch", new JsonObject
        {
            ["app"] = "https://www.google.com/search?q=weather+today"
        }).Allowed);

        Assert.True(policy.ValidateToolCall("launch", new JsonObject { ["app"] = "Microsoft Store" }).Allowed);
        Assert.False(policy.ValidateToolCall("act", new JsonObject
        {
            ["steps"] = new JsonArray(new JsonObject { ["kind"] = "typeText", ["target"] = "[37]", ["text"] = "Facebook" })
        }).RequiresConfirmation);

        Assert.False(policy.ValidateToolCall("launch", new JsonObject { ["app"] = "powershell.exe" }).Allowed);
        Assert.False(policy.ValidateToolCall("launch", new JsonObject { ["app"] = "cmd" }).Allowed);
        Assert.False(policy.ValidateToolCall("launch", new JsonObject { ["app"] = "chrome", ["args"] = new JsonArray("file:///C:/secret") }).Allowed);

        Assert.True(policy.ValidateToolCall("launch", new JsonObject { ["app"] = "ms-settings:display" }).Allowed);
        Assert.False(policy.ValidateToolCall("launch", new JsonObject { ["app"] = "ms-settings:display" }).RequiresConfirmation);

        var unknown = policy.ValidateToolCall("launch", new JsonObject { ["app"] = "customtool.exe" });
        Assert.True(unknown.Allowed);
        Assert.True(unknown.RequiresConfirmation);
    }

    [Fact]
    public void Window_Tool_Allows_Safe_Actions_And_Confirms_Close()
    {
        var policy = new SafetyPolicy();
        var minRes = policy.ValidateToolCall("window", new JsonObject { ["action"] = "minimize", ["window"] = "Notepad" });
        Assert.True(minRes.Allowed);
        Assert.False(minRes.RequiresConfirmation);

        var closeRes = policy.ValidateToolCall("window", new JsonObject { ["action"] = "close", ["window"] = "Notepad" });
        Assert.True(closeRes.Allowed);
        Assert.True(closeRes.RequiresConfirmation);

        Assert.False(policy.ValidateToolCall("window", new JsonObject { ["action"] = "destroy" }).Allowed);
    }

    [Fact]
    public void Guarded_Visual_Fallback_And_Foreground_Enforce_Budgets_And_Confirmation()
    {
        var policy = new SafetyPolicy
        {
            AllowGuardedVisualFallback = true,
            AllowGuardedForeground = true,
            MaxImagesPerTurn = 2
        };

        var lookBoth = new JsonObject { ["show"] = "both", ["window"] = "CapCut" };
        Assert.False(policy.ValidateToolCall("look", lookBoth, imagesUsedThisTurn: 0).RequiresConfirmation);
        Assert.False(policy.ValidateToolCall("look", lookBoth, imagesUsedThisTurn: 1).RequiresConfirmation);
        Assert.True(policy.ValidateToolCall("look", lookBoth, imagesUsedThisTurn: 2).RequiresConfirmation);

        var ungrounded = new JsonObject
        {
            ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["x"] = 100, ["y"] = 200 })
        };
        Assert.False(policy.ValidateToolCall("act", ungrounded).Allowed);

        var grounded = new JsonObject
        {
            ["screenshotId"] = "shot-123",
            ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["x"] = 100, ["y"] = 200 })
        };
        Assert.True(policy.ValidateToolCall("act", grounded).Allowed);

        var fg = policy.ValidateToolCall("act", new JsonObject
        {
            ["foreground"] = true,
            ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = "[5]" })
        });
        Assert.True(fg.Allowed);
        Assert.True(fg.RequiresConfirmation);
        Assert.True(fg.IsForegroundOnlyConfirmation);

        var badBurst = policy.ValidateToolCall("key_burst", new JsonObject
        {
            ["window"] = 123,
            ["keys"] = new JsonArray("down", "delete")
        });
        Assert.False(badBurst.Allowed);

        var goodBurst = policy.ValidateToolCall("key_burst", new JsonObject
        {
            ["window"] = 123,
            ["keys"] = new JsonArray("down", "right")
        });
        Assert.True(goodBurst.Allowed);
        Assert.True(goodBurst.RequiresConfirmation);
        Assert.True(goodBurst.IsForegroundOnlyConfirmation);
    }

    [Theory]
    [InlineData("1Password", "1Password.exe", true)]
    [InlineData("My Bank - Checkout", "chrome.exe", true)]
    [InlineData("Untitled - Notepad", "notepad.exe", false)]
    public void Detects_Sensitive_Windows(string title, string proc, bool expected)
    {
        Assert.Equal(expected, SafetyPolicy.IsSensitiveWindow(title, proc));
    }
}
