using HomeworkReminder.UpdateWorker;

if (args is ["--self-test"]) return 0;
if (args is not [var operation, var directory] || operation is not ("apply" or "recover")) return 2;
return await Transaction.RunAsync(operation, Path.GetFullPath(directory));
