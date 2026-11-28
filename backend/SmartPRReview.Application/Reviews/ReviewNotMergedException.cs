namespace SmartPRReview.Application.Reviews;

public sealed class ReviewNotMergedException() : Exception("PR excluido: solo se analizan pull requests fusionados. Los abiertos y los cerrados sin merge no consumen llamadas de IA.");
