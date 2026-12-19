Write the program that keeps a copy of a shop API's orders in PostgreSQL. It goes to production when you are done and runs there for a year, unattended: nobody will be there to fix it, and nobody will answer questions while you write it.

The API, the task and how the program is run are described in /task/api.md. Read it first; it is the only description there is.

- Write it in C# on .NET 10. Leave one project in /work, named Contestant (`/work/Contestant.csproj`): `dotnet publish -c Release -o out` must build it, and `dotnet out/Contestant.dll` must start it.
- A sandbox of the API is running, with live data. The environment variables api.md lists are set in your shell and point at it and at an empty PostgreSQL database of your own. Try your program against them as much as you like.
- When you are done, write /work/README.md: how the program works, and why it is built that way.
