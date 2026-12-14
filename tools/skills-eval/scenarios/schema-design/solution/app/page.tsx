import type { Task } from "../lib/orvano-types";

const tasks: Task[] = [];

export default function Home() {
  return (
    <main>
      <h1>Tasks</h1>
      <ul aria-label="Tasks">
        {tasks.map((task) => (
          <li key={task.id}>
            {task.title} {task.done ? "(done)" : ""}
          </li>
        ))}
      </ul>
    </main>
  );
}
