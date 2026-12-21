import { useCallback, useEffect, useState } from "react";
import { createRoot } from "react-dom/client";
import type { LearnExamAnswerValue, LearnExamChangedEvent, LearnExamView } from "../shared/learn-exam";
import { LearnExamPanel } from "./react/features/chat/components/LearnExamPanel";
import { initUiLocale, t } from "./react/i18n";
import "./learn-exam-page.css";

function LearnExamPage() {
  const [exam, setExam] = useState<LearnExamView | null>(null);
  const [error, setError] = useState("");

  const refresh = useCallback(async () => {
    const result = await window.learnExamPage.getExam().catch(() => null);
    if (!result?.ok || !result.exam) {
      setError(result?.error ?? t("learnExam.loadFailed"));
      return;
    }
    setError("");
    setExam(result.exam);
    document.title = t("learnExam.pageTitle", { title: result.exam.title });
  }, []);

  useEffect(() => {
    let disposed = false;
    const load = async () => {
      const result = await window.learnExamPage.getExam().catch(() => null);
      if (disposed) return;
      if (!result?.ok || !result.exam) {
        setError(result?.error ?? t("learnExam.loadFailed"));
        return;
      }
      setError("");
      setExam(result.exam);
      document.title = t("learnExam.pageTitle", { title: result.exam.title });
    };
    const off = window.learnExamPage.onChanged((event: LearnExamChangedEvent) => {
      if (!exam || event.examId === exam.examId) void load();
    });
    void load();
    return () => { disposed = true; off(); };
  }, [exam?.examId]);

  const saveAnswer = useCallback(async (questionId: string, answer: LearnExamAnswerValue | null) => {
    const result = await window.learnExamPage.saveAnswer(questionId, answer).catch(() => null);
    if (!result?.ok || !result.exam) return false;
    setExam(result.exam);
    return true;
  }, []);

  const saveNavigation = useCallback((activeQuestionId: string, flaggedQuestionIds: string[]) => {
    void window.learnExamPage.saveNavigation(activeQuestionId, flaggedQuestionIds).then((result) => {
      if (result.ok && result.exam) setExam(result.exam);
      else setError(t("learnExam.saveNavFailed"));
    }).catch(() => setError(t("learnExam.saveNavRetry")));
  }, []);

  const submit = useCallback(async () => {
    const result = await window.learnExamPage.submit().catch(() => null);
    if (!result?.ok || !result.exam) {
      setError(result?.error ?? t("learnExam.submitFailed"));
      return;
    }
    setError("");
    setExam(result.exam);
  }, []);

  const retry = useCallback(async () => {
    const result = await window.learnExamPage.retry().catch(() => null);
    if (!result?.ok || !result.exam) {
      setError(result?.error ?? t("learnExam.retryFailed"));
      return;
    }
    setError("");
    setExam(result.exam);
  }, []);

  if (!exam) return <main className="learn-exam-page-state" role={error ? "alert" : "status"}>{error || t("learnExam.loading")}</main>;
  return <div className="learn-exam-page-root">
    {error && <div className="learn-exam-page-error" role="alert">{error}<button onClick={() => void refresh()}>{t("learnExam.retry")}</button></div>}
    <LearnExamPanel exam={exam} onAnswerChange={saveAnswer} onNavigationChange={saveNavigation} onSubmit={submit} onRetry={retry} />
  </div>;
}

const root = document.getElementById("learn-exam-preview-root");
if (root) {
  void initUiLocale().finally(() => {
    createRoot(root).render(<LearnExamPage />);
  });
}
