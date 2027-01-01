using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using DesktopTwin.Services;

namespace DesktopTwin.Tests;

public sealed class McpAgentEnhancementsTests
{
    [Fact]
    public async Task act按图像像素和视图尺寸反算坐标并在后台点击时扣除客户区偏移()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        ConfigureObserver(bridge, width: 200, height: 100, left: 100, top: 50, scaleX: 2, scaleY: 2);
        var frameId = await ObserveFrameAsync(handler);

        var response = await CallToolAsync(handler, "desktop_act", new JsonObject
        {
            ["frameId"] = frameId,
            ["coordinateSpace"] = "image_pixels",
            ["viewWidth"] = 100,
            ["viewHeight"] = 50,
            ["focusFirst"] = false,
            ["verify"] = "none",
            ["evidence"] = "none",
            ["steps"] = new JsonArray
            {
                new JsonObject { ["action"] = "click", ["x"] = 50, ["y"] = 25 }
            }
        });

        Assert.False(IsError(response), response.ToJsonString());
        var arguments = bridge.ArgumentsByOperation["desktop_mouse_click"];
        Assert.Equal(300, arguments.GetProperty("x").GetInt32());
        Assert.Equal(150, arguments.GetProperty("y").GetInt32());
        var payload = Payload(response);
        Assert.Equal("image_pixels", payload["steps"]![0]!["coordinateSpace"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("image_fraction", "{\"x\":0.5,\"y\":0.5}", 300, 150)]
    [InlineData("normalized_1000", "{\"x\":500,\"y\":500}", 300, 150)]
    [InlineData("normalized_1000", "{\"x\":1000,\"y\":1000}", 499, 249)]
    public async Task act按比例坐标反算屏幕坐标(
        string coordinateSpace,
        string coordinates,
        int expectedX,
        int expectedY)
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        ConfigureObserver(bridge, width: 200, height: 100, left: 100, top: 50, scaleX: 2, scaleY: 2);
        var frameId = await ObserveFrameAsync(handler);
        var step = JsonNode.Parse(coordinates)!.AsObject();
        step["action"] = "move";

        var response = await CallToolAsync(handler, "desktop_act", new JsonObject
        {
            ["frameId"] = frameId,
            ["coordinateSpace"] = coordinateSpace,
            ["focusFirst"] = false,
            ["verify"] = "none",
            ["evidence"] = "none",
            ["steps"] = new JsonArray { step }
        });

        Assert.False(IsError(response));
        var arguments = bridge.ArgumentsByOperation["desktop_mouse_move"];
        Assert.Equal(expectedX, arguments.GetProperty("x").GetInt32());
        Assert.Equal(expectedY, arguments.GetProperty("y").GetInt32());
    }

    [Fact]
    public async Task act的非屏幕坐标空间必须提供frameId()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");

        var response = await CallToolAsync(handler, "desktop_act", new JsonObject
        {
            ["coordinateSpace"] = "image_fraction",
            ["steps"] = new JsonArray
            {
                new JsonObject { ["action"] = "move", ["x"] = 0.5, ["y"] = 0.5 }
            }
        });

        Assert.True(IsError(response));
        Assert.Equal("invalid_arguments", Payload(response)["code"]!.GetValue<string>());
        Assert.DoesNotContain("desktop_mouse_move", bridge.Operations);
    }

    [Fact]
    public async Task observe返回焦点选区文本并可按需读取文档文本()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        bridge.Results["desktop_get_focus_state"] = JsonSerializer.SerializeToElement(new
        {
            info = new
            {
                foregroundWindowId = 10,
                virtualScreen = new { left = 0, top = 0, width = 1920, height = 1080 }
            },
            focus = new
            {
                found = true,
                selectedText = "选中的文字",
                element = new
                {
                    elementId = 7,
                    name = "编辑框",
                    automationId = "Edit1",
                    className = "Edit",
                    controlType = "Edit",
                    bounds = new { left = 1, top = 2, width = 3, height = 4 }
                }
            }
        });
        bridge.Results["desktop_uia_tree"] = JsonSerializer.SerializeToElement(new
        {
            nodes = new[]
            {
                new
                {
                    elementId = 7,
                    depth = 0,
                    name = "编辑框",
                    automationId = "Edit1",
                    className = "Edit",
                    controlType = "Edit",
                    bounds = new { left = 1, top = 2, width = 3, height = 4 }
                }
            },
            count = 1,
            truncated = false,
            documentText = "完整文档",
            documentTextTruncated = false
        });

        var response = await CallToolAsync(handler, "desktop_observe", new JsonObject
        {
            ["includeScreenshot"] = false,
            ["includeWindows"] = false,
            ["includeDocumentText"] = true,
            ["documentTextMaxLength"] = 1234
        });

        Assert.False(IsError(response));
        var payload = Payload(response);
        Assert.Equal("选中的文字", payload["selectedText"]!.GetValue<string>());
        Assert.Equal("完整文档", payload["uia"]!["documentText"]!.GetValue<string>());
        var treeArguments = bridge.ArgumentsByOperation["desktop_uia_tree"];
        Assert.True(treeArguments.GetProperty("includeDocumentText").GetBoolean());
        Assert.Equal(1234, treeArguments.GetProperty("documentTextMaxLength").GetInt32());
    }

    [Fact]
    public async Task uia_find转发ancestor条件并返回歧义标记()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        bridge.Results["desktop_uia_find"] = JsonSerializer.SerializeToElement(new
        {
            elements = new[]
            {
                new { elementId = 1, name = "保存", controlType = "Button" },
                new { elementId = 2, name = "保存", controlType = "Button" }
            },
            count = 2,
            truncated = false,
            ambiguous = true,
            candidateCount = 2
        });

        var response = await CallToolAsync(handler, "desktop_uia_find", new JsonObject
        {
            ["automationId"] = "Save",
            ["ancestor"] = new JsonObject
            {
                ["className"] = "Dialog",
                ["controlType"] = "Window"
            }
        });

        Assert.False(IsError(response));
        var args = bridge.ArgumentsByOperation["desktop_uia_find"];
        Assert.Equal("Dialog", args.GetProperty("ancestor").GetProperty("className").GetString());
        Assert.True(Payload(response)["ambiguous"]!.GetValue<bool>());
    }

    [Fact]
    public async Task observe可按UIA节点生成标注图且不改变主图()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        var png = SolidPng(100, 100);
        ConfigureObserver(bridge, width: 100, height: 100, left: 0, top: 0, scaleX: 1, scaleY: 1, png: png);
        bridge.Results["desktop_get_focus_state"] = JsonSerializer.SerializeToElement(new
        {
            info = new
            {
                foregroundWindowId = 10,
                virtualScreen = new { left = 0, top = 0, width = 100, height = 100 }
            },
            focus = new { found = false }
        });
        bridge.Results["desktop_uia_tree"] = JsonSerializer.SerializeToElement(new
        {
            nodes = new[]
            {
                new
                {
                    elementId = 7,
                    depth = 0,
                    name = "OK",
                    automationId = "Ok",
                    className = "Button",
                    controlType = "Button",
                    bounds = new { left = 20, top = 20, width = 30, height = 10 }
                }
            },
            count = 1,
            truncated = false
        });

        var response = await CallToolAsync(handler, "desktop_observe", new JsonObject
        {
            ["includeWindows"] = false,
            ["annotate"] = true
        });

        Assert.False(IsError(response));
        var payload = Payload(response);
        Assert.NotNull(payload["screenshot"]);
        Assert.Single(payload["annotatedImage"]!["labels"]!.AsArray());
        var images = response["result"]!["content"]!.AsArray()
            .Where(item => item!["type"]!.GetValue<string>() == "image")
            .ToArray();
        Assert.Equal(2, images.Length);
        Assert.Equal(png, images[0]!["data"]!.GetValue<string>());
        Assert.NotEqual(png, images[1]!["data"]!.GetValue<string>());
    }

    [Fact]
    public async Task observe的keyframes用上一帧生成对比图()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        var first = SolidPng(40, 30, Color.White);
        var second = SolidPng(40, 30, Color.Black);
        ConfigureObserver(bridge, width: 40, height: 30, left: 0, top: 0, scaleX: 1, scaleY: 1, png: first);
        bridge.Results["desktop_get_info"] = JsonSerializer.SerializeToElement(new
        {
            foregroundWindowId = 10,
            virtualScreen = new { left = 0, top = 0, width = 40, height = 30 }
        });
        await CallToolAsync(handler, "desktop_observe", new JsonObject
        {
            ["includeUia"] = false,
            ["includeWindows"] = false,
            ["includeFocus"] = false
        });

        ConfigureObserver(bridge, width: 40, height: 30, left: 0, top: 0, scaleX: 1, scaleY: 1, png: second);
        var response = await CallToolAsync(handler, "desktop_observe", new JsonObject
        {
            ["includeUia"] = false,
            ["includeWindows"] = false,
            ["includeFocus"] = false,
            ["keyframes"] = true
        });

        Assert.False(IsError(response));
        var payload = Payload(response);
        Assert.Equal(88, payload["comparison"]!["width"]!.GetValue<int>());
        var images = response["result"]!["content"]!.AsArray()
            .Where(item => item!["type"]!.GetValue<string>() == "image")
            .ToArray();
        Assert.Equal(2, images.Length);
    }

    [Fact]
    public async Task act的operationId幂等重放并拒绝冲突请求体()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        var arguments = new JsonObject
        {
            ["operationId"] = "act-1",
            ["focusFirst"] = false,
            ["verify"] = "none",
            ["evidence"] = "none",
            ["steps"] = new JsonArray
            {
                new JsonObject { ["action"] = "move", ["x"] = 10, ["y"] = 20 }
            }
        };

        var first = await CallToolAsync(handler, "desktop_act", (JsonObject)arguments.DeepClone());
        var second = await CallToolAsync(handler, "desktop_act", (JsonObject)arguments.DeepClone());

        Assert.False(IsError(first));
        Assert.False(IsError(second));
        Assert.Equal("act-1", Payload(first)["operationId"]!.GetValue<string>());
        Assert.Equal("completed", Payload(second)["state"]!.GetValue<string>());
        Assert.Single(bridge.Operations.FindAll(item => item == "desktop_mouse_move"));

        var conflictArgs = (JsonObject)arguments.DeepClone();
        conflictArgs["steps"]![0]!["x"] = 99;
        var conflict = await CallToolAsync(handler, "desktop_act", conflictArgs);
        Assert.True(IsError(conflict));
        Assert.Equal("operation_conflict", Payload(conflict)["code"]!.GetValue<string>());

        var status = await CallToolAsync(handler, "desktop_status", new JsonObject
        {
            ["operationId"] = "act-1"
        });
        Assert.False(IsError(status));
        var statusPayload = Payload(status);
        Assert.Equal("action", statusPayload["kind"]!.GetValue<string>());
        Assert.Equal("completed", statusPayload["state"]!.GetValue<string>());
        Assert.Equal("desktop_act", statusPayload["tool"]!.GetValue<string>());
    }

    [Fact]
    public async Task act中途校验失败返回已执行步骤与未发送起点()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        var response = await CallToolAsync(handler, "desktop_act", new JsonObject
        {
            ["focusFirst"] = false,
            ["verify"] = "none",
            ["evidence"] = "none",
            ["steps"] = new JsonArray
            {
                new JsonObject { ["action"] = "move", ["x"] = 10, ["y"] = 20 },
                new JsonObject { ["action"] = "key" }
            }
        });

        Assert.True(IsError(response));
        var payload = Payload(response);
        Assert.Equal(1, payload["failedStep"]!.GetValue<int>());
        Assert.Equal(1, payload["haltedAtStep"]!.GetValue<int>());
        Assert.Equal(1, payload["notSentFromStep"]!.GetValue<int>());
        Assert.Single(payload["steps"]!.AsArray());
        Assert.Single(bridge.Operations.FindAll(item => item == "desktop_mouse_move"));
    }

    [Fact]
    public async Task act的expect焦点不符时拒绝发送且不执行动作()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        ConfigureFocus(bridge, 10, "Other", "Edit");

        var response = await CallToolAsync(handler, "desktop_act", new JsonObject
        {
            ["focusFirst"] = false,
            ["verify"] = "none",
            ["evidence"] = "none",
            ["steps"] = new JsonArray
            {
                new JsonObject
                {
                    ["action"] = "key",
                    ["key"] = "enter",
                    ["expect"] = new JsonObject
                    {
                        ["focused"] = new JsonObject { ["name"] = "Target" }
                    }
                }
            }
        });

        Assert.True(IsError(response));
        var payload = Payload(response);
        Assert.Equal("focus_changed", payload["errorCode"]!.GetValue<string>());
        Assert.Equal(0, payload["haltedAtStep"]!.GetValue<int>());
        Assert.Equal(0, payload["notSentFromStep"]!.GetValue<int>());
        Assert.Equal("not_sent", payload["steps"]![0]!["dispatch"]!.GetValue<string>());
        Assert.DoesNotContain("desktop_keyboard_key", bridge.Operations);
    }

    [Fact]
    public async Task act的expect接收窗口匹配时正常发送()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        ConfigureFocus(bridge, 42, "Target", "Edit");
        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = new[]
            {
                new
                {
                    windowId = 42,
                    title = "Target Window",
                    className = "TargetClass",
                    processId = 7
                }
            }
        });

        var response = await CallToolAsync(handler, "desktop_act", new JsonObject
        {
            ["focusFirst"] = false,
            ["verify"] = "none",
            ["evidence"] = "none",
            ["steps"] = new JsonArray
            {
                new JsonObject
                {
                    ["action"] = "move",
                    ["x"] = 10,
                    ["y"] = 20,
                    ["expect"] = new JsonObject
                    {
                        ["receiver"] = new JsonObject
                        {
                            ["windowId"] = 42,
                            ["titleContains"] = "Target"
                        }
                    }
                }
            }
        });

        Assert.False(IsError(response));
        Assert.Contains("desktop_mouse_move", bridge.Operations);
    }

    [Fact]
    public async Task act的toggle期望状态已反向满足时跳过动作()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        bridge.Results["desktop_uia_state"] = JsonSerializer.SerializeToElement(new
        {
            elementId = 77,
            toggleState = "On",
            hasComparableState = true
        });

        var response = await CallToolAsync(handler, "desktop_act", new JsonObject
        {
            ["focusFirst"] = false,
            ["verify"] = "none",
            ["evidence"] = "none",
            ["steps"] = new JsonArray
            {
                new JsonObject
                {
                    ["action"] = "toggle",
                    ["elementId"] = 77,
                    ["expect"] = new JsonObject { ["toggleState"] = "off" }
                }
            }
        });

        Assert.False(IsError(response));
        var step = Payload(response)["steps"]![0]!;
        Assert.True(step["alreadySatisfied"]!.GetValue<bool>());
        Assert.Equal("not_sent", step["dispatch"]!.GetValue<string>());
        Assert.Equal("confirmed", step["effect"]!.GetValue<string>());
        Assert.DoesNotContain("desktop_uia_invoke", bridge.Operations);
    }

    [Fact]
    public async Task act的toggle期望状态匹配时执行动作()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        bridge.Results["desktop_uia_state"] = JsonSerializer.SerializeToElement(new
        {
            elementId = 77,
            toggleState = "Off",
            hasComparableState = true
        });

        var response = await CallToolAsync(handler, "desktop_act", new JsonObject
        {
            ["focusFirst"] = false,
            ["verify"] = "none",
            ["evidence"] = "none",
            ["steps"] = new JsonArray
            {
                new JsonObject
                {
                    ["action"] = "toggle",
                    ["elementId"] = 77,
                    ["expect"] = new JsonObject { ["toggleState"] = "off" }
                }
            }
        });

        Assert.False(IsError(response));
        Assert.Contains("desktop_uia_invoke", bridge.Operations);
        Assert.Equal("toggle", bridge.ArgumentsByOperation["desktop_uia_invoke"].GetProperty("action").GetString());
    }

    [Fact]
    public async Task act的批内wait把拥有的模态窗口交接为后续目标并在关闭后恢复()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        bridge.ResultQueues["desktop_window_list"] = new Queue<JsonElement>(new[]
        {
            WindowList(new
            {
                windowId = 200,
                ownerWindowId = 100,
                title = "另存为",
                className = "#32770",
                processId = 8
            }),
            WindowList(new
            {
                windowId = 100,
                ownerWindowId = 0,
                title = "主窗口",
                className = "Main",
                processId = 7
            })
        });
        bridge.ResultQueues["desktop_get_focus_state"] = new Queue<JsonElement>(new[]
        {
            FocusState(200, "模态", "Edit"),
            FocusState(100, "主", "Edit")
        });

        var response = await CallToolAsync(handler, "desktop_act", new JsonObject
        {
            ["windowId"] = 100,
            ["focusFirst"] = false,
            ["detectWindows"] = false,
            ["verify"] = "none",
            ["evidence"] = "none",
            ["steps"] = new JsonArray
            {
                new JsonObject
                {
                    ["action"] = "wait",
                    ["window"] = new JsonObject
                    {
                        ["titleContains"] = "另存为",
                        ["ownerWindowId"] = 100
                    },
                    ["timeoutMs"] = 1000
                },
                new JsonObject { ["action"] = "key", ["key"] = "enter" },
                new JsonObject
                {
                    ["action"] = "wait",
                    ["window"] = new JsonObject
                    {
                        ["windowId"] = 200,
                        ["absent"] = true
                    },
                    ["timeoutMs"] = 1000
                },
                new JsonObject { ["action"] = "key", ["key"] = "escape" }
            }
        });

        Assert.False(IsError(response));
        var steps = Payload(response)["steps"]!.AsArray();
        Assert.Equal(200L, steps[0]!["handoff"]!["toWindowId"]!.GetValue<long>());
        Assert.Equal(100L, steps[2]!["restoredWindowId"]!.GetValue<long>());
        Assert.Equal(200L, steps[2]!["closedWindowId"]!.GetValue<long>());
        Assert.Contains("desktop_keyboard_key", bridge.Operations);
    }

    [Fact]
    public async Task act的after要求新窗口出现否则返回after_failed()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        bridge.ResultQueues["desktop_window_list"] = new Queue<JsonElement>(new[]
        {
            WindowList(new { windowId = 100, title = "旧窗口", className = "Old", processId = 1 }),
            WindowList(new { windowId = 100, title = "旧窗口", className = "Old", processId = 1 })
        });

        var failure = await CallToolAsync(handler, "desktop_act", new JsonObject
        {
            ["focusFirst"] = false,
            ["verify"] = "none",
            ["evidence"] = "none",
            ["after"] = new JsonObject
            {
                ["window"] = new JsonObject { ["titleContains"] = "报告" },
                ["requireChange"] = true,
                ["waitMs"] = 100,
                ["intervalMs"] = 50
            },
            ["steps"] = new JsonArray
            {
                new JsonObject { ["action"] = "move", ["x"] = 1, ["y"] = 2 }
            }
        });

        Assert.True(IsError(failure));
        Assert.Equal("after_failed", Payload(failure)["errorCode"]!.GetValue<string>());

        bridge.ResultQueues["desktop_window_list"] = new Queue<JsonElement>(new[]
        {
            WindowList(new { windowId = 100, title = "旧窗口", className = "Old", processId = 1 }),
            WindowList(new { windowId = 300, title = "报告", className = "Dialog", processId = 1 })
        });
        var success = await CallToolAsync(handler, "desktop_act", new JsonObject
        {
            ["focusFirst"] = false,
            ["verify"] = "none",
            ["evidence"] = "none",
            ["after"] = new JsonObject
            {
                ["window"] = new JsonObject { ["titleContains"] = "报告" },
                ["requireChange"] = true,
                ["waitMs"] = 500,
                ["intervalMs"] = 50
            },
            ["steps"] = new JsonArray
            {
                new JsonObject { ["action"] = "move", ["x"] = 1, ["y"] = 2 }
            }
        });

        Assert.False(IsError(success));
        Assert.True(Payload(success)["after"]!["satisfied"]!.GetValue<bool>());
        Assert.Equal(300, Payload(success)["after"]!["window"]!["windowId"]!.GetValue<int>());
    }

    [Fact]
    public async Task procedure_run支持operationId幂等回执()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "dt-procedure-test-" + Guid.NewGuid().ToString("N"));
        var store = new McpProcedureStore(directory);
        store.Save(new McpProcedure
        {
            Name = "move-only",
            Description = "test",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Steps = new List<McpProcedureStep>
            {
                new()
                {
                    Type = "act",
                    Arguments = new JsonObject
                    {
                        ["action"] = "move",
                        ["x"] = 1,
                        ["y"] = 2
                    }
                }
            }
        });
        try
        {
            var bridge = new TestBridge();
            var handler = new McpProtocolHandler(bridge, () => "pipe", procedureStore: store);
            var arguments = new JsonObject
            {
                ["operationId"] = "proc-1",
                ["name"] = "move-only",
                ["parameters"] = new JsonObject(),
                ["dryRun"] = true
            };

            var first = await CallToolAsync(handler, "desktop_procedure_run", (JsonObject)arguments.DeepClone());
            var second = await CallToolAsync(handler, "desktop_procedure_run", (JsonObject)arguments.DeepClone());

            Assert.False(IsError(first), first.ToJsonString());
            Assert.False(IsError(second));
            Assert.Equal("proc-1", Payload(first)["operationId"]!.GetValue<string>());
            Assert.Equal("completed", Payload(second)["state"]!.GetValue<string>());
            var status = await CallToolAsync(handler, "desktop_status", new JsonObject
            {
                ["operationId"] = "proc-1"
            });
            Assert.Equal("desktop_procedure_run", Payload(status)["tool"]!.GetValue<string>());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task wait步骤支持元素条件()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        bridge.Results["desktop_uia_find"] = JsonSerializer.SerializeToElement(new
        {
            elements = new[]
            {
                new { elementId = 9, name = "完成", controlType = "Button" }
            },
            count = 1,
            truncated = false
        });

        var response = await CallToolAsync(handler, "desktop_act", new JsonObject
        {
            ["focusFirst"] = false,
            ["verify"] = "none",
            ["evidence"] = "none",
            ["steps"] = new JsonArray
            {
                new JsonObject
                {
                    ["action"] = "wait",
                    ["element"] = new JsonObject
                    {
                        ["windowId"] = 10,
                        ["name"] = "完成",
                        ["controlType"] = "button"
                    },
                    ["timeoutMs"] = 500
                }
            }
        });

        Assert.False(IsError(response), response.ToJsonString());
        var step = Payload(response)["steps"]![0]!;
        Assert.Equal(9, step["element"]!["elementId"]!.GetValue<int>());
        Assert.Contains("desktop_uia_find", bridge.Operations);
    }

    [Fact]
    public async Task after_waitMs为0时仍立即检查一次()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        bridge.ResultQueues["desktop_window_list"] = new Queue<JsonElement>(new[]
        {
            WindowList(new { windowId = 100, title = "旧窗口", className = "Old", processId = 1 }),
            WindowList(new { windowId = 300, title = "报告", className = "Dialog", processId = 1 })
        });

        var response = await CallToolAsync(handler, "desktop_act", new JsonObject
        {
            ["focusFirst"] = false,
            ["verify"] = "none",
            ["evidence"] = "none",
            ["after"] = new JsonObject
            {
                ["window"] = new JsonObject { ["titleContains"] = "报告" },
                ["requireChange"] = true,
                ["waitMs"] = 0
            },
            ["steps"] = new JsonArray
            {
                new JsonObject { ["action"] = "move", ["x"] = 1, ["y"] = 2 }
            }
        });

        Assert.False(IsError(response), response.ToJsonString());
        Assert.True(Payload(response)["after"]!["satisfied"]!.GetValue<bool>());
    }

    [Fact]
    public async Task pause释放按住输入并阻止自动化工具直到resume()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        bridge.Results["desktop_release_inputs"] = JsonSerializer.SerializeToElement(new
        {
            keys = new[] { "A" },
            buttons = new[] { "left" },
            count = 2
        });

        var paused = await CallToolAsync(handler, "desktop_pause", new JsonObject());
        Assert.False(IsError(paused), paused.ToJsonString());
        var pausePayload = Payload(paused);
        Assert.True(pausePayload["paused"]!.GetValue<bool>());
        Assert.Equal(2, pausePayload["released"]!["count"]!.GetValue<int>());
        Assert.Contains("desktop_release_inputs", bridge.Operations);

        var blocked = await CallToolAsync(handler, "desktop_mouse_move", new JsonObject
        {
            ["x"] = 1,
            ["y"] = 2
        });
        Assert.True(IsError(blocked));
        Assert.Equal("paused", Payload(blocked)["code"]!.GetValue<string>());
        Assert.DoesNotContain("desktop_mouse_move", bridge.Operations);

        ConfigureObserver(bridge, 40, 30, 0, 0, 1, 1);
        var observed = await CallToolAsync(handler, "desktop_observe", new JsonObject
        {
            ["includeUia"] = false,
            ["includeWindows"] = false,
            ["includeFocus"] = false
        });
        Assert.False(IsError(observed), observed.ToJsonString());

        var resumed = await CallToolAsync(handler, "desktop_resume", new JsonObject());
        Assert.True(Payload(resumed)["resumed"]!.GetValue<bool>());
        var move = await CallToolAsync(handler, "desktop_mouse_move", new JsonObject
        {
            ["x"] = 1,
            ["y"] = 2
        });
        Assert.False(IsError(move), move.ToJsonString());
        Assert.Contains("desktop_mouse_move", bridge.Operations);
    }

    [Fact]
    public async Task release_inputs转发代理并返回释放结果()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        bridge.Results["desktop_release_inputs"] = JsonSerializer.SerializeToElement(new
        {
            keys = new[] { "A" },
            buttons = new[] { "left" },
            count = 2
        });

        var response = await CallToolAsync(handler, "desktop_release_inputs", new JsonObject());

        Assert.False(IsError(response));
        Assert.Equal(2, Payload(response)["count"]!.GetValue<int>());
        Assert.Contains("desktop_release_inputs", bridge.Operations);
    }

    [Fact]
    public async Task keyboard_key和mouse_button转发leaseMs与renew参数()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");

        var keyDown = await CallToolAsync(handler, "desktop_keyboard_key", new JsonObject
        {
            ["key"] = "A",
            ["action"] = "down",
            ["leaseMs"] = 60000
        });
        Assert.False(IsError(keyDown), keyDown.ToJsonString());
        var keyArgs = bridge.ArgumentsByOperation["desktop_keyboard_key"];
        Assert.Equal(60000, keyArgs.GetProperty("leaseMs").GetInt32());

        var keyRenew = await CallToolAsync(handler, "desktop_keyboard_key", new JsonObject
        {
            ["key"] = "A",
            ["action"] = "down",
            ["renew"] = true,
            ["leaseMs"] = 30000
        });
        Assert.False(IsError(keyRenew), keyRenew.ToJsonString());
        Assert.True(bridge.ArgumentsByOperation["desktop_keyboard_key"].GetProperty("renew").GetBoolean());

        var mouseDown = await CallToolAsync(handler, "desktop_mouse_button", new JsonObject
        {
            ["button"] = "left",
            ["action"] = "down",
            ["leaseMs"] = 45000
        });
        Assert.False(IsError(mouseDown), mouseDown.ToJsonString());
        Assert.Equal(45000, bridge.ArgumentsByOperation["desktop_mouse_button"].GetProperty("leaseMs").GetInt32());
    }

    [Fact]
    public async Task operation_cancel取消运行中的动作并返回cancelled回执()
    {
        var bridge = new CancellingBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        var owner = Task.Run(async () =>
        {
            try
            {
                await CallToolAsync(handler, "desktop_act", new JsonObject
                {
                    ["operationId"] = "cancel-running-1",
                    ["focusFirst"] = false,
                    ["verify"] = "none",
                    ["evidence"] = "none",
                    ["steps"] = new JsonArray
                    {
                        new JsonObject { ["action"] = "move", ["x"] = 10, ["y"] = 20 }
                    }
                });
                return false;
            }
            catch (OperationCanceledException)
            {
                return true;
            }
        });
        await bridge.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var cancel = await CallToolAsync(handler, "desktop_operation_cancel", new JsonObject
        {
            ["operationId"] = "cancel-running-1",
            ["waitMs"] = 1000
        });

        Assert.False(IsError(cancel), cancel.ToJsonString());
        var payload = Payload(cancel);
        Assert.True(payload["cancelRequested"]!.GetValue<bool>());
        Assert.Equal("cancelled", payload["state"]!.GetValue<string>());
        Assert.True(await owner);

        var status = await CallToolAsync(handler, "desktop_status", new JsonObject
        {
            ["operationId"] = "cancel-running-1"
        });
        Assert.Equal("cancelled", Payload(status)["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task desktop_batch顺序执行白名单工具并拒绝非白名单工具()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        bridge.Results["desktop_window_list"] = JsonSerializer.SerializeToElement(new
        {
            windows = Array.Empty<object>(),
            count = 0
        });

        var response = await CallToolAsync(handler, "desktop_batch", new JsonObject
        {
            ["steps"] = new JsonArray
            {
                new JsonObject { ["tool"] = "desktop_window_list" },
                new JsonObject
                {
                    ["tool"] = "desktop_mouse_move",
                    ["arguments"] = new JsonObject { ["x"] = 3, ["y"] = 4 }
                }
            }
        });

        Assert.False(IsError(response), response.ToJsonString());
        var payload = Payload(response);
        Assert.Equal(2, payload["ran"]!.GetValue<int>());
        Assert.Equal(2, payload["of"]!.GetValue<int>());
        Assert.True(payload["steps"]![1]!["ok"]!.GetValue<bool>());
        Assert.Contains("desktop_mouse_move", bridge.Operations);

        var denied = await CallToolAsync(handler, "desktop_batch", new JsonObject
        {
            ["steps"] = new JsonArray
            {
                new JsonObject
                {
                    ["tool"] = "desktop_terminal_exec",
                    ["arguments"] = new JsonObject { ["command"] = "whoami" }
                }
            }
        });
        Assert.True(IsError(denied));
        Assert.Equal(
            "batch_tool_not_allowed",
            Payload(denied)["steps"]![0]!["errorCode"]!.GetValue<string>());
    }

    [Fact]
    public async Task 后台点击前台被抢时报告focusViolation并尝试恢复()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        bridge.ResultQueues["desktop_get_info"] = new Queue<JsonElement>(new[]
        {
            ForegroundInfo(100),
            ForegroundInfo(200),
            ForegroundInfo(100)
        });
        bridge.Results["desktop_mouse_click"] = JsonSerializer.SerializeToElement(new
        {
            clicked = true
        });

        var response = await CallToolAsync(handler, "desktop_mouse_click", new JsonObject
        {
            ["x"] = 5,
            ["y"] = 6,
            ["windowId"] = 50,
            ["delivery"] = "background"
        });

        Assert.False(IsError(response), response.ToJsonString());
        var payload = Payload(response);
        Assert.True(payload["focusViolation"]!.GetValue<bool>());
        Assert.Equal(100L, payload["foregroundBefore"]!.GetValue<long>());
        Assert.Equal(200L, payload["foregroundAfter"]!.GetValue<long>());
        Assert.True(payload["focusRestored"]!.GetValue<bool>());
        Assert.Contains("desktop_window_focus", bridge.Operations);
    }

    [Fact]
    public async Task process_launch转发profile与captureOutput参数()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        bridge.Results["desktop_process_launch"] = JsonSerializer.SerializeToElement(new
        {
            started = true,
            processId = 123,
            profileName = "game1",
            captureOutput = true
        });

        var response = await CallToolAsync(handler, "desktop_process_launch", new JsonObject
        {
            ["target"] = @"C:\Windows\System32\cmd.exe",
            ["arguments"] = "/c echo hi",
            ["profileName"] = "game1",
            ["profileRedirectTemp"] = true,
            ["redirectUserProfile"] = false,
            ["captureOutput"] = true,
            ["waitSeconds"] = 10
        });

        Assert.False(IsError(response), response.ToJsonString());
        var arguments = bridge.ArgumentsByOperation["desktop_process_launch"];
        Assert.Equal("game1", arguments.GetProperty("profileName").GetString());
        Assert.True(arguments.GetProperty("profileRedirectTemp").GetBoolean());
        Assert.True(arguments.GetProperty("captureOutput").GetBoolean());
        Assert.Equal(10, arguments.GetProperty("waitSeconds").GetInt32());
    }

    [Fact]
    public void procedure_store保留最近两个历史版本并支持恢复和删除()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "dt-proc-history-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new McpProcedureStore(directory);
            static McpProcedure Make(string description) => new()
            {
                Name = "demo",
                Description = description,
                Steps = new List<McpProcedureStep>
                {
                    new()
                    {
                        Type = "wait",
                        Arguments = new JsonObject { ["timeoutMs"] = 10 }
                    }
                }
            };

            store.Save(Make("v1"), overwrite: false);
            store.Save(Make("v2"), overwrite: true);
            store.Save(Make("v3"), overwrite: true);

            var versions = store.ListVersions("demo");
            Assert.Equal(3, versions.Count);
            Assert.Equal(0, versions[0].Version);
            Assert.True(versions[0].IsCurrent);
            Assert.Equal("v3", versions[0].Description);
            Assert.Equal("v2", versions[1].Description);
            Assert.Equal("v1", versions[2].Description);
            Assert.Equal("v2", store.LoadVersion("demo", 1).Description);
            Assert.Equal("v1", store.LoadVersion("demo", 2).Description);

            store.Save(Make("v4"), overwrite: true);
            versions = store.ListVersions("demo");
            Assert.Equal(3, versions.Count);
            Assert.Equal("v4", versions[0].Description);
            Assert.Equal("v3", versions[1].Description);
            Assert.Equal("v2", versions[2].Description);
            var missing = Assert.Throws<McpProcedureException>(
                () => store.LoadVersion("demo", 3));
            Assert.Equal("procedure_version_not_found", missing.Code);

            var restored = store.RestoreVersion("demo", 2);
            Assert.Equal("v2", restored.Description);
            Assert.Equal("v2", store.LoadOrThrow("demo").Description);
            versions = store.ListVersions("demo");
            Assert.Equal("v2", versions[0].Description);
            Assert.Equal("v4", versions[1].Description);
            Assert.Equal("v3", versions[2].Description);

            Assert.True(store.Delete("demo"));
            Assert.Empty(store.ListVersions("demo"));
            var gone = Assert.Throws<McpProcedureException>(
                () => store.LoadVersion("demo", 1));
            Assert.Equal("procedure_version_not_found", gone.Code);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task procedure_versions与restore工具可读取并恢复旧版()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "dt-proc-tool-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new McpProcedureStore(directory);
            static McpProcedure Make(string description) => new()
            {
                Name = "demo",
                Description = description,
                Steps = new List<McpProcedureStep>
                {
                    new()
                    {
                        Type = "wait",
                        Arguments = new JsonObject { ["timeoutMs"] = 10 }
                    }
                }
            };

            store.Save(Make("v1"), overwrite: false);
            store.Save(Make("v2"), overwrite: true);
            var bridge = new TestBridge();
            var handler = new McpProtocolHandler(bridge, () => "pipe", procedureStore: store);

            var versions = await CallToolAsync(
                handler,
                "desktop_procedure_versions",
                new JsonObject { ["name"] = "demo" });
            Assert.False(IsError(versions), versions.ToJsonString());
            Assert.Equal(2, Payload(versions)["count"]!.GetValue<int>());
            Assert.True(Payload(versions)["versions"]![0]!["isCurrent"]!.GetValue<bool>());
            Assert.Equal(
                "v1",
                Payload(versions)["versions"]![1]!["description"]!.GetValue<string>());

            var old = await CallToolAsync(
                handler,
                "desktop_procedure_get",
                new JsonObject { ["name"] = "demo", ["version"] = 1 });
            Assert.False(IsError(old), old.ToJsonString());
            Assert.Equal("v1", Payload(old)["description"]!.GetValue<string>());

            var runOld = await CallToolAsync(
                handler,
                "desktop_procedure_run",
                new JsonObject { ["name"] = "demo", ["version"] = 1, ["dryRun"] = true });
            Assert.False(IsError(runOld), runOld.ToJsonString());

            var restore = await CallToolAsync(
                handler,
                "desktop_procedure_restore",
                new JsonObject { ["name"] = "demo", ["version"] = 1 });
            Assert.False(IsError(restore), restore.ToJsonString());
            Assert.True(Payload(restore)["restored"]!.GetValue<bool>());

            var current = await CallToolAsync(
                handler,
                "desktop_procedure_get",
                new JsonObject { ["name"] = "demo" });
            Assert.Equal("v1", Payload(current)["description"]!.GetValue<string>());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task procedure录制保留expect与after()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "dt-proc-record-" + Guid.NewGuid().ToString("N"));
        try
        {
            var bridge = new TestBridge();
            bridge.Results["desktop_window_list"] = WindowList(new
            {
                windowId = 10,
                processId = 42,
                title = "Untitled - Notepad",
                className = "Notepad",
                visible = true,
                bounds = new { left = 0, top = 0, width = 500, height = 400 }
            });
            bridge.Results["desktop_get_focus_state"] = FocusState(10, "Edit1", "Edit");
            var store = new McpProcedureStore(directory);
            var handler = new McpProtocolHandler(bridge, () => "pipe", procedureStore: store);

            var start = await CallToolAsync(
                handler,
                "desktop_procedure_record_start",
                new JsonObject { ["name"] = "demo" });
            Assert.False(IsError(start), start.ToJsonString());

            var act = await CallToolAsync(handler, "desktop_act", new JsonObject
            {
                ["windowId"] = 10,
                ["focusFirst"] = false,
                ["verify"] = "none",
                ["evidence"] = "none",
                ["steps"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["action"] = "move",
                        ["x"] = 3,
                        ["y"] = 4,
                        ["expect"] = new JsonObject
                        {
                            ["receiver"] = new JsonObject { ["windowId"] = 10 }
                        }
                    }
                },
                ["after"] = new JsonObject
                {
                    ["window"] = new JsonObject { ["titleContains"] = "Notepad" },
                    ["waitMs"] = 0,
                    ["intervalMs"] = 50
                }
            });
            Assert.False(IsError(act), act.ToJsonString());

            var stop = await CallToolAsync(
                handler,
                "desktop_procedure_record_stop",
                new JsonObject());
            Assert.False(IsError(stop), stop.ToJsonString());

            var procedure = store.LoadOrThrow("demo");
            var step = Assert.Single(procedure.Steps);
            Assert.NotNull(step.Arguments["expect"]);
            Assert.Equal(
                10,
                step.Arguments["expect"]!["receiver"]!["windowId"]!.GetValue<int>());
            Assert.NotNull(step.After);
            Assert.Equal(
                "Notepad",
                step.After!["window"]!["titleContains"]!.GetValue<string>());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task observeProfile应用档位预设并保留显式覆盖()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        ConfigureObserver(bridge, 100, 80, 0, 0, 1, 1);
        bridge.Results["desktop_uia_tree"] = JsonSerializer.SerializeToElement(new
        {
            nodes = Array.Empty<object>(),
            count = 0,
            truncated = false
        });

        var fast = await CallToolAsync(handler, "desktop_observe", new JsonObject
        {
            ["observeProfile"] = "fast",
            ["includeFocus"] = false,
            ["includeWindows"] = false,
            ["maxNodes"] = 75
        });
        Assert.False(IsError(fast), fast.ToJsonString());
        var fastUia = bridge.ArgumentsByOperation["desktop_uia_tree"];
        Assert.Equal(4, fastUia.GetProperty("maxDepth").GetInt32());
        Assert.Equal(75, fastUia.GetProperty("maxNodes").GetInt32());
        Assert.Equal("fast", Payload(fast)["profile"]!.GetValue<string>());
        Assert.Contains("desktop_screenshot", bridge.Operations);

        var thoroughBridge = new TestBridge();
        var thoroughHandler = new McpProtocolHandler(thoroughBridge, () => "pipe");
        ConfigureObserver(thoroughBridge, 100, 80, 0, 0, 1, 1);
        thoroughBridge.Results["desktop_uia_tree"] = JsonSerializer.SerializeToElement(new
        {
            nodes = Array.Empty<object>(),
            count = 0,
            truncated = false
        });
        var thorough = await CallToolAsync(thoroughHandler, "desktop_observe", new JsonObject
        {
            ["observeProfile"] = "thorough",
            ["includeFocus"] = false,
            ["includeWindows"] = false
        });
        Assert.False(IsError(thorough), thorough.ToJsonString());
        var thoroughUia = thoroughBridge.ArgumentsByOperation["desktop_uia_tree"];
        Assert.Equal(12, thoroughUia.GetProperty("maxDepth").GetInt32());
        Assert.Equal(2000, thoroughUia.GetProperty("maxNodes").GetInt32());
        Assert.Equal("thorough", Payload(thorough)["profile"]!.GetValue<string>());
        Assert.Contains("desktop_screenshot", thoroughBridge.Operations);
    }

    [Fact]
    public async Task window_set转发参数并允许批处理()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        bridge.Results["desktop_window_set"] = JsonSerializer.SerializeToElement(new
        {
            windowId = 10,
            state = "move_resize",
            bounds = new { left = 1, top = 2, width = 300, height = 200 }
        });

        var response = await CallToolAsync(handler, "desktop_window_set", new JsonObject
        {
            ["windowId"] = 10,
            ["state"] = "move_resize",
            ["x"] = 1,
            ["y"] = 2,
            ["width"] = 300,
            ["height"] = 200
        });
        Assert.False(IsError(response), response.ToJsonString());
        var arguments = bridge.ArgumentsByOperation["desktop_window_set"];
        Assert.Equal("move_resize", arguments.GetProperty("state").GetString());
        Assert.Equal(300, arguments.GetProperty("width").GetInt32());
        Assert.Equal(200, arguments.GetProperty("height").GetInt32());

        var batched = await CallToolAsync(handler, "desktop_batch", new JsonObject
        {
            ["steps"] = new JsonArray
            {
                new JsonObject
                {
                    ["tool"] = "desktop_window_set",
                    ["arguments"] = new JsonObject
                    {
                        ["windowId"] = 10,
                        ["state"] = "show_noactivate"
                    }
                }
            }
        });
        Assert.False(IsError(batched), batched.ToJsonString());
        Assert.True(Payload(batched)["steps"]![0]!["ok"]!.GetValue<bool>());
    }

    private static JsonElement ForegroundInfo(long windowId) =>
        JsonSerializer.SerializeToElement(new
        {
            foregroundWindowId = windowId,
            virtualScreen = new { left = 0, top = 0, width = 1920, height = 1080 }
        });

    private static async Task<string> ObserveFrameAsync(McpProtocolHandler handler)
    {
        var response = await CallToolAsync(handler, "desktop_observe", new JsonObject
        {
            ["includeUia"] = false,
            ["includeWindows"] = false,
            ["includeFocus"] = false
        });
        Assert.False(IsError(response));
        return Payload(response)["frameId"]!.GetValue<string>();
    }

    private static void ConfigureObserver(
        TestBridge bridge,
        int width,
        int height,
        int left,
        int top,
        double scaleX,
        double scaleY,
        string? png = null)
    {
        bridge.Results["desktop_get_info"] = JsonSerializer.SerializeToElement(new
        {
            foregroundWindowId = 10,
            virtualScreen = new { left = 0, top = 0, width = 1920, height = 1080 }
        });
        bridge.Results["desktop_screenshot"] = JsonSerializer.SerializeToElement(new
        {
            data = png ?? SolidPng(width, height),
            mimeType = "image/png",
            width,
            height,
            left,
            top,
            scaleX,
            scaleY,
            screenWidth = (int)Math.Round(width * scaleX),
            screenHeight = (int)Math.Round(height * scaleY)
        });
    }

    private static void ConfigureFocus(TestBridge bridge, long windowId, string name, string controlType)
    {
        bridge.Results["desktop_get_focus_state"] = JsonSerializer.SerializeToElement(new
        {
            info = new
            {
                foregroundWindowId = windowId,
                virtualScreen = new { left = 0, top = 0, width = 1920, height = 1080 }
            },
            focus = new
            {
                found = true,
                element = new
                {
                    elementId = 5,
                    name,
                    automationId = "Edit1",
                    className = "Edit",
                    controlType,
                    patterns = new[] { "ValuePattern" }
                }
            }
        });
    }

    private static JsonElement WindowList(object window) =>
        JsonSerializer.SerializeToElement(new { windows = new[] { window } });

    private static JsonElement FocusState(long windowId, string name, string controlType) =>
        JsonSerializer.SerializeToElement(new
        {
            info = new
            {
                foregroundWindowId = windowId,
                virtualScreen = new { left = 0, top = 0, width = 1920, height = 1080 }
            },
            focus = new
            {
                found = true,
                element = new
                {
                    elementId = 5,
                    name,
                    automationId = "Edit1",
                    className = "Edit",
                    controlType,
                    patterns = new[] { "ValuePattern" }
                }
            }
        });

    private static string SolidPng(int width, int height, Color? color = null)
    {
        using var bitmap = new Bitmap(width, height);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(color ?? Color.White);
        }

        using var stream = new MemoryStream();
        bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
        return Convert.ToBase64String(stream.ToArray());
    }

    private static async Task<JsonObject> CallToolAsync(
        McpProtocolHandler handler,
        string toolName,
        JsonObject arguments)
    {
        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = toolName,
                ["arguments"] = arguments
            }
        };
        return (await handler.HandleAsync(request, CancellationToken.None))!.AsObject();
    }

    private static bool IsError(JsonObject response) =>
        response["result"]?["isError"] is JsonValue value && value.GetValue<bool>();

    private static JsonObject Payload(JsonObject response) =>
        (JsonObject)response["result"]!["structuredContent"]!;

    private sealed class CancellingBridge : IMcpAgentBridge
    {
        public TaskCompletionSource<bool> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<McpAgentResult> ExecuteAsync(
            string pipeName,
            string operation,
            JsonElement arguments,
            CancellationToken cancellationToken)
        {
            Started.TrySetResult(true);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new OperationCanceledException(cancellationToken);
        }
    }

    private sealed class TestBridge : IMcpAgentBridge
    {
        public List<string> Operations { get; } = new();

        public Dictionary<string, JsonElement> Results { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, Queue<JsonElement>> ResultQueues { get; } =
            new(StringComparer.Ordinal);

        public Dictionary<string, JsonElement> ArgumentsByOperation { get; } =
            new(StringComparer.Ordinal);

        public Task<McpAgentResult> ExecuteAsync(
            string pipeName,
            string operation,
            JsonElement arguments,
            CancellationToken cancellationToken)
        {
            Operations.Add(operation);
            ArgumentsByOperation[operation] = arguments.Clone();
            if (ResultQueues.TryGetValue(operation, out var queue) && queue.Count > 0)
            {
                return Task.FromResult(McpAgentResult.Success(queue.Dequeue()));
            }

            if (Results.TryGetValue(operation, out var configured))
            {
                return Task.FromResult(McpAgentResult.Success(configured));
            }

            return Task.FromResult(McpAgentResult.Success(
                JsonSerializer.SerializeToElement(new { ok = true })));
        }
    }
}
