# CallThread

**Follow C# code from the button click to the database.** CallThread gives AI coding assistants the C# compiler's view of
your solution: who really calls a method, what a rename touches, and what happens end to end when a feature runs.

It is a local, read-only [MCP](https://modelcontextprotocol.io) server built on Roslyn. It works with Claude Code and any
other MCP client.

```
> trace_flow HandleSubmitAsync

Checkout.HandleSubmitAsync  src/WebApp/Components/Pages/Checkout/Checkout.razor:101
└─ Checkout.HandleValidSubmitAsync  src/WebApp/Components/Pages/Checkout/Checkout.razor:111
   └─ BasketState.CheckoutAsync  src/WebApp/Services/BasketState.cs:78
      └─ OrderingService.CreateOrder  src/WebApp/Services/OrderingService.cs:12
         └─ [HTTP] POST /api/Orders/ ⇒ Ordering.API: OrdersApi.CreateOrderAsync  src/Ordering.API/Apis/OrdersApi.cs:118
            └─ ISender.Send(CreateOrderCommand) ⇒ CreateOrderCommandHandler.Handle  …/CreateOrderCommandHandler.cs:29
               ├─ [bus] publish OrderStartedIntegrationEvent ⇒ Basket.API: OrderStartedIntegrationEventHandler.Handle
               ├─ IOrderRepository.Add ⇒ OrderRepository (DI: Scoped, Extensions.cs:49)
               └─ IUnitOfWork.SaveEntitiesAsync ⇒ OrderingContext  …/OrderingContext.cs:47
```

<sub>Checkout in [dotnet/eShop](https://github.com/dotnet/eShop), shortened: one call, three services.</sub>

## Why

Assistants explore code by searching text. That misses calls made through interfaces, mixes up methods that share a name,
and loses the trail wherever .NET code hands over without a direct call: dependency injection, MediatR, HTTP, message
buses. CallThread asks the compiler instead, and knows how those frameworks connect.

| Tool | Question |
| --- | --- |
| `find_references` | Who uses this symbol, or exactly this overload? What would a rename touch? |
| `callers` | Which endpoints, jobs and user actions end up here? |
| `trace_flow` | What happens from this endpoint, method, message or event onwards? |
| `find_symbol` | Where is it declared? |
| `get_source` | Show me just these members |

Fourteen more tools, for DI registrations, endpoints, the EF Core model, the impact of a git diff and others, are
[available on request](docs/tools.md).

## See what a pull request reaches

The [VS Code extension](vscode/README.md) shows the same picture for the changes on your branch. Here a pull request adds a
gift message at checkout. Red is what changed; the path runs from the page, through the API of another service, to the entity,
which got a new column but no migration.

![Impact graph from Checkout.razor through POST /api/orders to the Order entity](docs/images/change-impact.png)

## Does it help?

For one kind of question, yes. In real Claude Code sessions with Sonnet 5.6 on nopCommerce (390,000 lines), eight "who
calls this?" questions cost **17% less and took 8% less time**, with answers about as good. The questions and the pass mark
were [committed before the test](benchmarks/callers-test.md).

<details>
<summary>The questions, and what each one cost</summary>

| | Question, as asked | With | Without | Cost |
| --- | --- | ---: | ---: | ---: |
| 1 | What can a visitor do that ends up running IShoppingCartService.MigrateShoppingCartAsync? list every way in, plugins included | $0.208 | $0.283 | -26% |
| 2 | What are all the ways a customer's reward points balance can change through IRewardPointService.AddRewardPointsHistoryEntryAsync? go up to the action or order step that causes it | $0.282 | $0.269 | +5% |
| 3 | I want to add a required parameter to IEncryptionService.CreatePasswordHash. what code has to change, tests included? | $0.076 | $0.089 | -15% |
| 4 | Who calls ICustomerService.ApplyDiscountCouponCodeAsync outside of tests? | $0.040 | $0.071 | -44% |
| 5 | Where do gift card codes get generated? list each place that calls GenerateGiftCardCode and what the user did to get there | $0.138 | $0.155 | -11% |
| 6 | IShoppingCartService.DeleteShoppingCartItemAsync has two overloads. which code calls the one that takes an item id instead of the item itself? | $0.070 | $0.088 | -20% |
| 7 | Would renaming ICustomerService.InsertCustomerAddressAsync break anything? which places call it, plugins and tests included | $0.048 | $0.064 | -25% |
| 8 | What can cause an order to be voided through IOrderProcessingService.VoidOfflineAsync? | $0.063 | $0.094 | -33% |

Average of three sessions with CallThread and three without. Setup: Claude Code 2.1.352, `claude-sonnet-5-6` at medium
effort, [nopCommerce](https://github.com/nopSolutions/nopCommerce) at commit `ccb4dcc`. Each session asked all eight
questions in this order. The [full answers and token counts](benchmarks/data/callers-2026-12-23.json) are in the repository.

</details>

It isn't a general token saver. Across mixed questions the difference was about 6%, which may be chance, and with Opus
there was none. An early scripted benchmark of this project claimed 79%; [live sessions showed otherwise](benchmarks/README.md).

## Get started

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) and a solution that restores and builds. CallThread isn't
on NuGet yet, so build it from source:

```bash
git clone https://github.com/MirzaHB/CallThread
cd CallThread
dotnet build -c Release
claude mcp add callthread --scope user -- dotnet "$PWD/src/CallThread.Server/bin/Release/net10.0/callthread.dll"
```

Open Claude Code anywhere inside a C# repository, check the connection with `/mcp`, and ask *"who calls
`OrderService.PlaceAsync`?"* or *"what happens when someone checks out?"*

- The solution loads in the background: about 6 seconds until the first answer on eShop, 16 on nopCommerce. After that,
  most answers take well under a second and follow your edits.
- If an answer starts with `⚠`, some projects didn't load fully. It says which and what to do, usually `dotnet restore`.

There is also a [Claude Code plugin](docs/development.md#trying-a-local-build) with a skill that tells Claude when to use
the tools.

## Limits

- It shows what code *can* reach, not which conditions stop it at run time. Reflection and assembly scanning are invisible to it.
- Large solutions need memory: about 1.3 GB for nopCommerce.
- Projects your machine can't build, such as MAUI without its workload, are skipped, and answers say so.

## More

[Tools and options](docs/tools.md) · [Architecture](docs/architecture.md) · [Development](docs/development.md) ·
[Benchmarks](benchmarks/README.md)

Built with AI coding agents (Claude Code). Licensed under [MIT](LICENSE).
