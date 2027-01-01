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
    public async Task task工具锁定输入法和观看模式并幂等恢复()
    {
        var bridge = new TestBridge();
        var host = new TestHostController();
        var handler = new McpProtocolHandler(bridge, () => "pipe", host);
        ConfigureInputMethod(bridge);

        var begin = await CallToolAsync(handler, "desktop_task_begin", new JsonObject
        {
            ["requestId"] = "task-req-1"
        });
        Assert.False(IsError(begin));
        var beginPayload = Payload(begin);
        var taskId = beginPayload["taskId"]!.GetValue<string>();
        Assert.Equal("plainLayout", beginPayload["inputMethod"]!.GetValue<string>());
        Assert.True(beginPayload["inputMethodGuard"]!["effective"]!.GetValue<bool>());
        Assert.True(beginPayload["viewerProtected"]!.GetValue<bool>());
        Assert.Contains("desktop_input_method_lock", bridge.Operations);
        Assert.Contains("desktop_task_lock_viewer", host.Calls);

        var replayed = await CallToolAsync(handler, "desktop_task_begin", new JsonObject
        {
            ["requestId"] = "task-req-1"
        });
        Assert.True(Payload(replayed)["reused"]!.GetValue<bool>());
        Assert.Single(bridge.Operations.FindAll(item => item == "desktop_input_method_lock"));
        Assert.Single(host.Calls.FindAll(item => item == "desktop_task_lock_viewer"));

        var conflict = await CallToolAsync(handler, "desktop_task_begin", new JsonObject
        {
            ["requestId"] = "task-req-1",
            ["inputMethod"] = "preserve"
        });
        Assert.True(IsError(conflict));
        Assert.Equal("operation_conflict", Payload(conflict)["code"]!.GetValue<string>());

        var busy = await CallToolAsync(handler, "desktop_task_begin", new JsonObject());
        Assert.True(IsError(busy));
        Assert.Equal("task_busy", Payload(busy)["code"]!.GetValue<string>());

        var status = await CallToolAsync(handler, "desktop_status", new JsonObject());
        Assert.Equal("active", Payload(status)["task"]!["state"]!.GetValue<string>());

        var end = await CallToolAsync(handler, "desktop_task_end", new JsonObject
        {
            ["taskId"] = taskId
        });
        Assert.False(IsError(end));
        var endPayload = Payload(end);
        Assert.Equal("ended", endPayload["state"]!.GetValue<string>());
        Assert.True(endPayload["restored"]!.GetValue<bool>());
        Assert.Contains("desktop_input_method_restore", bridge.Operations);
        Assert.Contains("desktop_task_unlock_viewer", host.Calls);
        Assert.True(endPayload["inputMethodGuard"]!["restored"]!.GetValue<bool>());

        var idle = await CallToolAsync(handler, "desktop_task_end", new JsonObject());
        Assert.True(Payload(idle)["alreadyEnded"]!.GetValue<bool>());
        var statusAfter = await CallToolAsync(handler, "desktop_status", new JsonObject());
        Assert.Null(Payload(statusAfter)["task"]);
    }

    [Fact]
    public async Task task_begin输入法未确认时回滚且不占用任务()
    {
        var bridge = new TestBridge();
        var host = new TestHostController();
        var handler = new McpProtocolHandler(bridge, () => "pipe", host);
        bridge.Results["desktop_input_method_lock"] = JsonSerializer.SerializeToElement(new
        {
            requested = "plainLayout",
            locked = true,
            effective = false,
            status = "pending"
        });

        var response = await CallToolAsync(handler, "desktop_task_begin", new JsonObject());

        Assert.True(IsError(response));
        Assert.Equal("input_method_unconfirmed", Payload(response)["code"]!.GetValue<string>());
        Assert.Contains("desktop_input_method_restore", bridge.Operations);
        Assert.DoesNotContain("desktop_task_lock_viewer", host.Calls);
        var status = await CallToolAsync(handler, "desktop_status", new JsonObject());
        Assert.Null(Payload(status)["task"]);
    }

    [Fact]
    public async Task task_begin可保留输入法与查看模式()
    {
        var bridge = new TestBridge();
        var host = new TestHostController();
        var handler = new McpProtocolHandler(bridge, () => "pipe", host);

        var response = await CallToolAsync(handler, "desktop_task_begin", new JsonObject
        {
            ["inputMethod"] = "preserve",
            ["protectViewer"] = false
        });

        Assert.False(IsError(response));
        Assert.DoesNotContain("desktop_input_method_lock", bridge.Operations);
        Assert.Empty(host.Calls);
        var end = await CallToolAsync(handler, "desktop_task_end", new JsonObject());
        Assert.False(IsError(end));
        Assert.True(Payload(end)["restored"]!.GetValue<bool>());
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
    public async Task task期间低层键盘工具执行前重新确认输入法布局()
    {
        var bridge = new TestBridge();
        var host = new TestHostController();
        var handler = new McpProtocolHandler(bridge, () => "pipe", host);
        ConfigureInputMethod(bridge);
        var begin = await CallToolAsync(handler, "desktop_task_begin", new JsonObject());
        Assert.False(IsError(begin), begin.ToJsonString());
        bridge.Operations.Clear();

        var response = await CallToolAsync(handler, "desktop_keyboard_key", new JsonObject
        {
            ["key"] = "enter"
        });

        Assert.False(IsError(response));
        Assert.Equal(
            new[] { "desktop_input_method_ensure", "desktop_keyboard_key" },
            bridge.Operations.Take(2).ToArray());
        await CallToolAsync(handler, "desktop_task_end", new JsonObject());
    }

    [Fact]
    public async Task task_begin缺少主进程观看模式控制时拒绝并回滚输入法()
    {
        var bridge = new TestBridge();
        var handler = new McpProtocolHandler(bridge, () => "pipe");
        ConfigureInputMethod(bridge);

        var response = await CallToolAsync(handler, "desktop_task_begin", new JsonObject());

        Assert.True(IsError(response));
        Assert.Equal("viewer_protection_unavailable", Payload(response)["code"]!.GetValue<string>());
        Assert.Contains("desktop_input_method_restore", bridge.Operations);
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

    private static void ConfigureInputMethod(TestBridge bridge)
    {
        bridge.Results["desktop_input_method_lock"] = JsonSerializer.SerializeToElement(new
        {
            requested = "plainLayout",
            locked = true,
            effective = true,
            status = "locked",
            currentLayout = "0x04090409",
            previousLayout = "0x08040804"
        });
        bridge.Results["desktop_input_method_restore"] = JsonSerializer.SerializeToElement(new
        {
            requested = "preserve",
            locked = false,
            effective = true,
            status = "idle",
            restored = true,
            currentLayout = "0x08040804"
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

    private sealed class TestHostController : IMcpHostController
    {
        public List<string> Calls { get; } = new();

        public bool Handles(string toolName) => false;

        public Task<McpHostResult> ExecuteAsync(
            string toolName,
            JsonObject arguments,
            CancellationToken cancellationToken)
        {
            Calls.Add(toolName);
            return Task.FromResult(McpHostResult.Success(new JsonObject
            {
                ["watchMode"] = true,
                ["viewerProtected"] = toolName == "desktop_task_lock_viewer",
                ["taskViewerLocked"] = toolName == "desktop_task_lock_viewer"
            }));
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
