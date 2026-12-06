# Облачные вычисления. Лабораторная № 3

Параллельное решение 100 учебных задач Proof-of-Work. Поместите `ParallelPowSolver.cs`
в `DC.Compute` из [репозитория преподавателя](https://github.com/k-shpak-bsu/DCPublic).
В `DC.App/MainWindow.xaml.cs` добавьте в массив `_implementations`:

```csharp
("Parallel SHA-256", new ParallelPowSolver()),
```

Валидатор преподавателя не меняется. В WPF выберите Parallel SHA-256, нажмите Start, затем Validate All Results.
