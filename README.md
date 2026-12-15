# Cronograph - Simple Cronjob runner

<!-- MarkdownTOC -->
- [Overview](#overview)
- [Features](#features)
- [Usage](#usage)
- [UserInterface](#UserInterface)
<!-- /MarkdownTOC -->

## Overview

Simple Cronjob runner created as a HangFire replacement for the times where you just need an inprocess job execution engine. Hangfire can be found [here](https://www.hangfire.io/).
Cronograph is easily testable and integrates well into Microsoft.Extensions.DependencyInjection. 

Install the Cronograph nuget package using the following command in the package manager console window

```
PM> Install-Package Cronograph
```

The Nuget package can be found [here](https://www.nuget.org/packages/Cronograph)

## Features

The following features are found in Cronograph:
 * Single process job execution
 * Recurring jobs based on Cron schedules
 * Fire-and-forget jobs
 * Delayed run-once jobs

The following features are NOT found in Cronograph:
 * Scaling out on multiple physical processes and servers
 * Job Continuations
 * Groups/batches of jobs
 * Automatic retries

## Usage

In order just to get the simplest cron job up and running in a minimal ASP.NET Core API. Do the following:

```csharp
using Cronograph;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddCronograph(builder.Configuration);
var app = builder.Build();
var cronograph = app.Services.GetRequiredService<ICronograph>();
cronograph.AddJob("Test job", (cancellationToken) => { Console.WriteLine("Boom!"); return Task.CompletedTask; }, "*/10 * * * * *");
app.Run();
```

Cronograph also supports cron job classes using the interface IScheduledService. This can be acheived in the following way:

```csharp
using Cronograph;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddCronograph(builder.Configuration);
var app = builder.Build();
var cronograph = app.Services.GetRequiredService<ICronograph>();
cronograph.AddScheduledService<MyService>("Test service", "*/10 * * * * *");
app.Run();
```

And with the following scheduled service:

```csharp
public class MyService : IScheduledService
{
    public Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Console.WriteLine("Scheduled service boom!");
        return Task.CompletedTask;
    }
}
```

## Replacing and removing jobs

Adding a job under a name that exists replaces its action, cron and time zone. While the cron and time zone stay
the same, the job keeps its stored next fire time, so a time missed while the app was down fires once at startup.
`RemoveJob(name)` removes a job for good.

## Time

Cronograph runs on the registered `TimeProvider` (`TimeProvider.System` unless you register another), so tests can
drive it with `FakeTimeProvider`.

## Postgres

```
PM> Install-Package Cronograph.Postgres
```

```csharp
using Cronograph.Postgres;

builder.Services.AddCronograph(builder.Configuration);
builder.Services.AddCronographPostgres(connectionString); // or an NpgsqlDataSource
```

The store creates its own `cronograph` schema on first use, keeps each job with its next and last fire times and no
run history. A job added with `isSingleton: true` takes a Postgres advisory lock while it fires, so it fires on one
host only when several share the database.

## UserInterface

Crongraph has a simple user interface to visualize the jobs currently registred on the system. Add the following NuGET package:

```
PM> Install-Package Cronograph.UI
```

And then add the following line of code to your program.cs:

```csharp
using Cronograph.UI;

var app = builder.Build();
 // Add this..
app.UseCronographUI();

app.Run();
```

And you should be able to see the user interface on https://YourFantasticMachineAnd:port/Cronograph

![Cronograph UI](https://github.com/UtopleMan/Cronograph/blob/main/images/ui.png?raw=true)

